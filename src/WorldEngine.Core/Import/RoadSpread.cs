using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The last step of the roads plan (2026-12-02): parts road surfaces that lie on each other without a
    /// junction between them, and joins dead ends that stop just short of another road's end.
    ///
    /// Carriageways of one motorway are mapped 12 to 17 m apart and the game's 4-lane highway is 20 m
    /// wide; frontage roads and ramps run beside the street they left. Pieces running alongside each
    /// other (within 25 degrees) at one height, sharing no end, are moved apart by half the overlap each,
    /// the two ends of a piece together, evened out along the road so a push becomes a gentle bend; no
    /// end further than <see cref="CapMetres"/>, and an end on the map's edge not at all. What moving
    /// cannot part gets a narrower road type where the planner has one.
    ///
    /// It runs before rail, paths, road names, traffic control and the other Layers are planned, so
    /// they work from the places the roads are built at. (First tried in the mod just before building:
    /// those Layers then looked for roads where they no longer were.)
    /// </summary>
    public static class RoadSpread
    {
        /// <summary>How far an end may be moved aside, in metres; 0 switches the parting off.</summary>
        public static double CapMetres = 8d;
        /// <summary>The reach of a dead end towards another road's end, in metres; 0 switches the joining off.</summary>
        public static double SnapMetres = 6d;
        /// <summary>Whether a piece still lying on another gets a narrower road type.</summary>
        public static bool Narrow = true;
        /// <summary>Rounds of moving aside.</summary>
        public static int Rounds = 12;

        /// <summary>A dead end on the surface of a road ending there reaches this far at most.</summary>
        internal const double SurfaceReachMetres = 14d;
        /// <summary>Below this height between two roads, one above the other, a move may not bring them closer.</summary>
        internal const double CrossingRoomMetres = 12d;
        /// <summary>From this height between them, two overlapping roads count as one above the other.</summary>
        internal const double StackedMetres = 3d;
        /// <summary>Rounds of taking back the moves that break a rule; each round only removes moves. If moves still break one after these, none is made.</summary>
        internal const int TakeBackRounds = 12;
        /// <summary>A ground road's end is not moved to ground this much higher or lower than where it was planned.</summary>
        internal const double BedMetres = 0.75d;
        private const double CellMetres = 48d;
        private const string MapEdge = "map-edge";

        internal sealed class Result
        {
            public int LyingBefore, LyingAfter, EndsMoved, Narrowed, DeadEndsJoined, TakenBack;
            public bool GaveUp;
            public double FurthestMetres, FurthestJoinMetres;
            public List<string> Joined = new List<string>();

            public string Note()
            {
                if (LyingBefore == 0 && DeadEndsJoined == 0) return string.Empty;
                var parts = new List<string>();
                if (LyingBefore > 0)
                    parts.Add(LyingBefore + " road pieces lay on a road beside them with no junction between (mapped closer together than the game's roads are wide); "
                        + EndsMoved + " road ends were moved aside, the furthest " + FurthestMetres.ToString("0.0", CultureInfo.InvariantCulture) + " m"
                        + (Narrowed > 0 ? ", and " + Narrowed + " pieces got a narrower road type" : string.Empty) + "; " + LyingAfter + " still overlap");
                if (DeadEndsJoined > 0)
                    parts.Add(DeadEndsJoined + " dead ends that stopped just short of another road's end were joined to it (the furthest moved "
                        + FurthestJoinMetres.ToString("0.0", CultureInfo.InvariantCulture) + " m): " + string.Join("; ", Joined.Take(40)) + (Joined.Count > 40 ? "; ..." : string.Empty));
                return "Overlapping roads: " + string.Join(". ", parts);
            }
        }

        internal static Result Apply(RoadsPlan plan, RoadCatalogue? catalogue, Func<double, double, double>? ground = null, WaterPlan? water = null,
            List<ReportEntry>? report = null)
        {
            var result = new Result();
            IReadOnlyList<RoadSubmission> pieces = plan.Submissions;
            if (pieces.Count == 0 || catalogue == null || (CapMetres <= 0 && SnapMetres <= 0)) return result;
            var types = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (RoadType t in catalogue.Types) types[t.PrefabId] = t.WidthMeters;
            var width = new double[pieces.Count];
            for (int i = 0; i < width.Length; i++) width[i] = types.TryGetValue(pieces[i].PrefabId, out double w) && w > 0 ? w : 8d;
            var crossings = new GroundCrossings.Grid();
            foreach (RoadSubmission piece in pieces) crossings.Add(piece);
            if (CapMetres > 0) Part(plan, pieces, width, types, result, catalogue, ground ?? ((x, z) => 0d), water, crossings);
            var roadTypes = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            if (SnapMetres > 0) JoinDeadEnds(pieces, width, result, roadTypes, ground, crossings);
            var source = plan.SourceDataset;
            var map = plan.SourceContext;
            if (source != null && map != null)
            {
                var ways = new Lazy<ILookup<string, Transport.TransportWay>>(() => source.Ways.ToLookup(RoadsLayer.SourceId, StringComparer.Ordinal));
                GroundCrossingRepair.Apply(plan, roadTypes, crossings, Mapped, ground, water, report);

                RoadPoint[] Mapped(RoadSubmission s) => ways.Value[s.SourceId].FirstOrDefault()?.OrderedNodeIds.Select(id =>
                {
                    var point = map.RealToCS2(source.GetNode(id).Coordinate);
                    return new RoadPoint(point.X, point.Z);
                }).ToArray() ?? Array.Empty<RoadPoint>();
            }
            return result;
        }

        internal static bool IsWet(RoadSubmission p, double width, WaterPlan? water)
        {
            if (water == null || p.Level != 0) return false;
            double reach = width / 2d + 3d;
            for (int k = 0; k <= 8; k++)
            {
                RoadPoint at = RoadsFinish.PointAt(p, k / 8d), a = RoadsFinish.PointAt(p, Math.Max(0d, k / 8d - 0.02d)), b = RoadsFinish.PointAt(p, Math.Min(1d, k / 8d + 0.02d));
                double dx = b.X - a.X, dz = b.Z - a.Z, l = Math.Sqrt(dx * dx + dz * dz);
                double nx = l > 0 ? -dz / l * reach : 0, nz = l > 0 ? dx / l * reach : 0;
                if (water.IsWaterAt(at.X, at.Z) || water.IsWaterAt(at.X + nx, at.Z + nz) || water.IsWaterAt(at.X - nx, at.Z - nz)) return true;
            }
            return false;
        }

        // The shortest the game takes for this piece (as the clean-up has it): half the width or the type's minimum edge,
        // at least 8 m, plus 0.16 m; doubled when an end meets another road.
        private static double Minimum(RoadSubmission s, IReadOnlyDictionary<string, RoadType> types, bool connected)
        {
            if (!types.TryGetValue(s.PrefabId, out RoadType? type)) return s.MinimumLengthMetres;
            // The piece's own minimum too: the planner may ask more of it than the type does.
            return Math.Max(s.MinimumLengthMetres, (Math.Max(type.WidthMeters / 2d, Math.Max(8d, type.MinimumEdgeLengthMeters ?? 0d)) + 0.16d) * (connected ? 2d : 1d));
        }

        // The game folds a bend tighter than half the road's width.
        private static double Radius(RoadSubmission s) => RoadCurveFit.MinimumRadius(s.Start, s.Control1, s.Control2, s.End);
        private static double HalfWidth(RoadSubmission s, IReadOnlyDictionary<string, RoadType> types) =>
            types.TryGetValue(s.PrefabId, out RoadType? type) ? type.WidthMeters / 2d : 4d;

        private static double Height(RoadSubmission s, double t) =>
            s.Level == 0 ? 0d : s.StartElevationMetres + (s.EndElevationMetres - s.StartElevationMetres) * t;

        internal static bool WithinBudget(double x, double z, double dx, double dz) =>
            (x + dx) * (x + dx) + (z + dz) * (z + dz)
                <= Math.Max(StreetScores.MaximumEndMove * StreetScores.MaximumEndMove, x * x + z * z);

        private static void Part(RoadsPlan plan, IReadOnlyList<RoadSubmission> pieces, double[] width, Dictionary<string, double> types, Result result,
            RoadCatalogue catalogue, Func<double, double, double> ground, WaterPlan? water, GroundCrossings.Grid crossings)
        {
            int n = pieces.Count;
            var shift = new Dictionary<string, (double X, double Z)>(StringComparer.Ordinal);
            (double X, double Z) P(RoadSubmission s, bool start)
            {
                RoadPoint p = start ? s.Start : s.End;
                return shift.TryGetValue(start ? s.StartEndpoint : s.EndEndpoint, out var d) ? (p.X + d.X, p.Z + d.Z) : (p.X, p.Z);
            }

            // Every piece whose middle lies on the surface of another piece alongside it: the pair, by how much, which way to part.
            // Within a round the shifts are fixed. Look up endpoints and normalise
            // directions once per piece, rather than once for each nearby pair.
            var lines = new ((double X, double Z) Start, double Length, double X, double Z)[n];
            List<(int I, int J, double Deficit, double AwayX, double AwayZ)> Overlaps()
            {
                var found = new List<(int, int, double, double, double)>();
                var cells = new Dictionary<(long, long), List<int>>();
                var mid = new (double X, double Z)[n];
                for (int i = 0; i < n; i++)
                {
                    var a = P(pieces[i], true); var b = P(pieces[i], false);
                    double x = b.X - a.X, z = b.Z - a.Z;
                    double length = Math.Sqrt(x * x + z * z);
                    lines[i] = length < 1d ? default : (a, length, x / length, z / length);
                    mid[i] = ((a.X + b.X) / 2d, (a.Z + b.Z) / 2d);
                    var key = ((long)Math.Floor(mid[i].X / CellMetres), (long)Math.Floor(mid[i].Z / CellMetres));
                    if (!cells.TryGetValue(key, out var list)) cells.Add(key, list = new List<int>());
                    list.Add(i);
                }
                for (int i = 0; i < n; i++)
                {
                    RoadSubmission s = pieces[i];
                    if (lines[i].Length < 1d) continue;
                    double dirX = lines[i].X, dirZ = lines[i].Z;
                    var cell = ((long)Math.Floor(mid[i].X / CellMetres), (long)Math.Floor(mid[i].Z / CellMetres));
                    for (long dx = -1; dx <= 1; dx++)
                        for (long dz = -1; dz <= 1; dz++)
                        {
                            if (!cells.TryGetValue((cell.Item1 + dx, cell.Item2 + dz), out var near)) continue;
                            foreach (int j in near)
                            {
                                if (j == i) continue;
                                RoadSubmission o = pieces[j];
                                if (o.StartEndpoint == s.StartEndpoint || o.StartEndpoint == s.EndEndpoint || o.EndEndpoint == s.StartEndpoint || o.EndEndpoint == s.EndEndpoint) continue;
                                var (oa, ol, odX, odZ) = lines[j];
                                if (ol < 1d) continue;
                                if (Math.Abs(dirX * odX + dirZ * odZ) < 0.906d) continue;
                                double t = ((mid[i].X - oa.X) * odX + (mid[i].Z - oa.Z) * odZ) / ol;
                                if (t <= 0.02d || t >= 0.98d) continue;
                                // The same height there, whatever the levels say: a ramp down to an underpass starts beside the street it left.
                                if (Math.Abs(Height(s, 0.5d) - Height(o, t)) > 5d) continue;
                                double footX = oa.X + odX * t * ol, footZ = oa.Z + odZ * t * ol;
                                double distance = Math.Sqrt((mid[i].X - footX) * (mid[i].X - footX) + (mid[i].Z - footZ) * (mid[i].Z - footZ));
                                double deficit = (width[i] + width[j]) / 2d + 0.5d - distance;
                                if (deficit <= 0.25d || distance < 0.5d) continue;
                                found.Add((i, j, deficit, (mid[i].X - footX) / distance, (mid[i].Z - footZ) / distance));
                            }
                        }
                }
                return found;
            }

            var joints = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            void Link(string id, string to) { if (!joints.TryGetValue(id, out var list)) joints.Add(id, list = new List<string>()); list.Add(to); }
            foreach (RoadSubmission s in pieces) { Link(s.StartEndpoint, s.EndEndpoint); Link(s.EndEndpoint, s.StartEndpoint); }
            bool Fixed(string id) => id.StartsWith(MapEdge, StringComparison.Ordinal);

            // A road keeps a smooth line: where just two pieces meet, the move is evened out with the neighbours'.
            void Even()
            {
                var next = new Dictionary<string, (double X, double Z)>(StringComparer.Ordinal);
                foreach (var j in joints)
                {
                    if (Fixed(j.Key)) continue;
                    shift.TryGetValue(j.Key, out var own);
                    if (j.Value.Count != 2) { if (own.X != 0d || own.Z != 0d) next[j.Key] = own; continue; }
                    shift.TryGetValue(j.Value[0], out var one);
                    shift.TryGetValue(j.Value[1], out var two);
                    double x = own.X * 0.5d + (one.X + two.X) * 0.25d, z = own.Z * 0.5d + (one.Z + two.Z) * 0.25d;
                    if (x * x + z * z > 0.0001d) next[j.Key] = (x, z);
                }
                shift.Clear();
                foreach (var e in next) shift[e.Key] = e.Value;
            }

            for (int round = 0; round < Rounds; round++)
            {
                var overlaps = Overlaps();
                if (round == 0) result.LyingBefore = overlaps.Count;
                if (overlaps.Count == 0) break;
                var push = new Dictionary<string, (double X, double Z, int Count)>(StringComparer.Ordinal);
                void Add(string id, double x, double z)
                {
                    // An end on the map's edge stays there: moved, it leaves the map and loses its outside connection.
                    if (Fixed(id)) return;
                    push[id] = push.TryGetValue(id, out var p) ? (p.X + x, p.Z + z, p.Count + 1) : (x, z, 1);
                }
                foreach (var o in overlaps)
                {
                    double x = o.AwayX * o.Deficit / 2d, z = o.AwayZ * o.Deficit / 2d;
                    Add(pieces[o.I].StartEndpoint, x, z); Add(pieces[o.I].EndEndpoint, x, z);
                    Add(pieces[o.J].StartEndpoint, -x, -z); Add(pieces[o.J].EndEndpoint, -x, -z);
                }
                foreach (var p in push)
                {
                    shift.TryGetValue(p.Key, out var was);
                    double x = was.X + p.Value.X / p.Value.Count, z = was.Z + p.Value.Z / p.Value.Count;
                    double size = Math.Sqrt(x * x + z * z);
                    if (size > CapMetres) { x *= CapMetres / size; z *= CapMetres / size; }
                    shift[p.Key] = (x, z);
                }
                if (round < Rounds - 1) Even();
            }

            // Spreading is not a junction merge. Count the distance already spent at the
            // mapped node, including on a divided street. Never push a long merge farther.
            // Remove the shared shift before clash checks so every incident arm agrees.
            if (plan.SourceGraph != null && plan.SourceContext != null)
            {
                var mapped = plan.SourceGraph.Nodes.ToDictionary(node => node.StableId, node => node.Coordinate, StringComparer.Ordinal);
                foreach (var piece in pieces)
                {
                    CheckMove(piece.StartEndpoint, piece.Start);
                    CheckMove(piece.EndEndpoint, piece.End);
                }

                void CheckMove(string key, RoadPoint at)
                {
                    if (!shift.TryGetValue(key, out var delta)) return;
                    string id = key.StartsWith("divided:", StringComparison.Ordinal) ? key.Substring("divided:".Length) : key;
                    if (!mapped.TryGetValue(id, out var coordinate)) return;
                    var point = plan.SourceContext.LocalToCS2(coordinate);
                    if (!WithinBudget(at.X - point.X, at.Z - point.Z, delta.X, delta.Z))
                        shift.Remove(key);
                }
            }

            // The plan takes the moves: every piece at an end moves with it, its handle on that side too. A move that
            // puts a road on another it did not touch before, without the height the game wants between them, is taken
            // back (in Honolulu a street pushed off one road landed on the motorway beside it): the planner's own
            // clearance model is asked before and after.
            var roadTypes = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            // Only pairs involving a proposed move can gain a clash. Retain the original
            // candidate set while rolling back moves, including both ends of every changed piece.
            bool[] moving = pieces.Select(p => shift.ContainsKey(p.StartEndpoint) || shift.ContainsKey(p.EndEndpoint)).ToArray();
            int[] candidates = Enumerable.Range(0, n).Where(i => moving[i]).ToArray();
            // Every pair of outlines that overlap: whether the game's height between them is missing, and the height there is.
            Dictionary<(int, int), (bool Clash, double Gap)> Clashes()
            {
                var found = new Dictionary<(int, int), (bool, double)>();
                foreach (Clearance.Overlap o in Clearance.Overlaps(pieces, p => types.TryGetValue(p.PrefabId, out double w) && w > 0 ? w : 8d, ground,
                    anchor: i => true, changing: moving))
                {
                    var m = Clearance.Measure(o, (i, t, here) => pieces[i].Level == 0 ? here : pieces[i].HeightAt(t), pieces, roadTypes,
                        i => Clearance.Elevated(pieces[i], ground), actualUpperRange: true);
                    var pair = (Math.Min(o.A, o.B), Math.Max(o.A, o.B));
                    if (!found.TryGetValue(pair, out var was) || m.Gap < was.Item2) found[pair] = (m.Gap < m.Need || (found.ContainsKey(pair) && was.Item1), m.Gap);
                }
                return found;
            }
            // (A piece that does not move keeps the length the planner fitted for it; a moved one is measured again.)
            var planned = pieces.Select(p => (p.Start, p.Control1, p.Control2, p.End, Fitted: p.FittedLengthMetres)).ToArray();
            void Take()
            {
                foreach (int i in candidates)
                {
                    RoadSubmission p = pieces[i];
                    crossings.Remove(p);
                    shift.TryGetValue(p.StartEndpoint, out var a);
                    shift.TryGetValue(p.EndEndpoint, out var b);
                    p.Start = new RoadPoint(planned[i].Start.X + a.X, planned[i].Start.Z + a.Z);
                    p.Control1 = new RoadPoint(planned[i].Control1.X + a.X, planned[i].Control1.Z + a.Z);
                    p.Control2 = new RoadPoint(planned[i].Control2.X + b.X, planned[i].Control2.Z + b.Z);
                    p.End = new RoadPoint(planned[i].End.X + b.X, planned[i].End.Z + b.Z);
                    p.FittedLengthMetres = shift.ContainsKey(p.StartEndpoint) || shift.ContainsKey(p.EndEndpoint) ? double.NaN : planned[i].Fitted;
                    crossings.Add(p);
                }
            }
            if (shift.Count > 0)
            {
                // Already overlapping outlines (or two arms of a junction) can still gain a
                // new centre-line crossing. Compare piece identities, even on the same street.
                var crossed = new HashSet<(int, RoadSubmission)>();
                foreach (int i in candidates)
                    foreach (var hit in crossings.Hits(pieces[i])) crossed.Add((i, hit.Other));
                Dictionary<(int, int), (bool Clash, double Gap)> before = Clashes();
                var meets = pieces.SelectMany(p => new[] { p.StartEndpoint, p.EndEndpoint }).GroupBy(e => e, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                double[] least = pieces.Select(p => Minimum(p, roadTypes, meets[p.StartEndpoint] > 1 || meets[p.EndEndpoint] > 1)).ToArray();
                bool[] longEnough = pieces.Select((p, i) => RoadsFinish.LengthOf(p) >= least[i]).ToArray();
                double[] bend = pieces.Select(p => Math.Min(Radius(p), HalfWidth(p, roadTypes))).ToArray();
                // Nor into planned water: in Amsterdam streets moved aside off each other went into the canal beside them.
                bool Wet(int i) => IsWet(pieces[i], width[i], water);
                // Nor off the bed the ground was graded into for it: on a slope, a road moved 8 m aside stands on ground
                // up to metres higher or lower (Monaco gained 13 reversals of grade). An end keeps within 0.75 m of its height.
                bool OffItsBed(int i)
                {
                    RoadSubmission p = pieces[i];
                    if (p.Level != 0) return false;
                    return Math.Abs(ground(p.Start.X, p.Start.Z) - ground(planned[i].Start.X, planned[i].Start.Z)) > BedMetres
                        || Math.Abs(ground(p.End.X, p.End.Z) - ground(planned[i].End.X, planned[i].End.Z)) > BedMetres;
                }
                var wetBefore = new bool[n];
                for (int i = 0; i < n; i++)
                    if (shift.ContainsKey(pieces[i].StartEndpoint) || shift.ContainsKey(pieces[i].EndEndpoint)) wetBefore[i] = Wet(i);
                for (int attempt = 0; attempt < TakeBackRounds && shift.Count > 0; attempt++)
                {
                    Take();
                    // A road that passes over or under another may move too (2026-12-02; it was held in place at first), as long
                    // as the height between the two does not shrink while under CrossingRoomMetres: moved 8 m along a sloping deck,
                    // four San Francisco bridges had come out up to 0.7 m short of the clearance planned for them.
                    var fresh = new HashSet<(int, int)>();
                    foreach (int i in candidates)
                        if ((shift.ContainsKey(pieces[i].StartEndpoint) || shift.ContainsKey(pieces[i].EndEndpoint))
                            && crossings.Hits(pieces[i]).Any(hit => !crossed.Contains((i, hit.Other))))
                            fresh.Add((i, i));
                    foreach (var now in Clashes())
                    {
                        bool known = before.TryGetValue(now.Key, out var was);
                        // (Only where one road really is above the other: side by side on the ground the "height between" is the ground's own
                        // unevenness, and counting that took every move back in San Francisco.)
                        bool stacked = known ? was.Gap >= StackedMetres : now.Value.Gap >= StackedMetres;
                        if ((now.Value.Clash && !(known && was.Clash)) || (stacked && now.Value.Gap < CrossingRoomMetres && now.Value.Gap < (known ? was.Gap : double.MaxValue) - 0.02d))
                            fresh.Add(now.Key);
                    }
                    // Nor may a move leave a piece shorter than the game takes (its two ends moved towards each other),
                    // or bent tighter than half its width where it was not before.
                    for (int i = 0; i < n; i++)
                        if ((shift.ContainsKey(pieces[i].StartEndpoint) || shift.ContainsKey(pieces[i].EndEndpoint)) && (Radius(pieces[i]) < bend[i] - 1e-6 || (!wetBefore[i] && Wet(i)) || OffItsBed(i)))
                            fresh.Add((i, i));
                    for (int i = 0; i < n; i++)
                        if (longEnough[i] && (shift.ContainsKey(pieces[i].StartEndpoint) || shift.ContainsKey(pieces[i].EndEndpoint)) && RoadsFinish.LengthOf(pieces[i]) < least[i])
                            fresh.Add((i, i));
                    if (fresh.Count == 0) break;
                    foreach ((int a, int b) in fresh)
                        foreach (int k in new[] { a, b }) { shift.Remove(pieces[k].StartEndpoint); shift.Remove(pieces[k].EndEndpoint); }
                    result.TakenBack += fresh.Count;
                    if (attempt == TakeBackRounds - 1) { shift.Clear(); result.GaveUp = true; }
                }
                Take();
                for (int i = 0; i < n; i++)
                    if (shift.ContainsKey(pieces[i].StartEndpoint) || shift.ContainsKey(pieces[i].EndEndpoint))
                    {
                        var original = pieces[i].CopyGeometry();
                        (original.Start, original.Control1, original.Control2, original.End, original.FittedLengthMetres) = planned[i];
                        plan.BeforeSpread[pieces[i]] = original;
                        Recut(pieces[i], i, ground);
                    }
            }
            result.EndsMoved = shift.Count;
            result.FurthestMetres = shift.Count == 0 ? 0d : shift.Values.Max(v => Math.Sqrt(v.X * v.X + v.Z * v.Z));
            shift.Clear();

            var left = Overlaps();
            if (Narrow && left.Count > 0)
            {
                // What moving aside could not part gets a narrower road type where the planner has one (never a highway).
                foreach (var o in left.OrderByDescending(o => o.Deficit))
                    foreach (int k in width[o.I] >= width[o.J] ? new[] { o.I, o.J } : new[] { o.J, o.I })
                    {
                        RoadSubmission? narrow = plan.NarrowForShape(pieces[k]);
                        if (narrow == null || !types.TryGetValue(narrow.PrefabId, out double w) || w >= width[k] - 0.1d) continue;
                        pieces[k].PrefabId = narrow.PrefabId;
                        pieces[k].MinimumLengthMetres = narrow.MinimumLengthMetres;
                        width[k] = w;
                        result.Narrowed++;
                        break;
                    }
                left = Overlaps();
            }
            result.LyingAfter = left.Count;
        }

        // A piece whose geometry changed: the parts it is retried in are cut again from the new geometry (as DeckClearance does).
        internal static void Recut(RoadSubmission s, int index, Func<double, double, double>? ground)
        {
            if (s.RetryParts.Count == 0) return;
            double minimum = s.RetryParts[0].MinimumLengthMetres;
            s.RetryParts = Array.Empty<RoadSubmission>();
            RoadsFinish.AddRetryParts(s, "spread:" + index.ToString(CultureInfo.InvariantCulture), minimum, ground);
        }

        /// <summary>
        /// Two dead ends 3 m apart facing each other (the piece between them was too short to plan), or
        /// one carriageway stopping beside the end of the divided road it should run into: the dead end
        /// becomes that end. Its road keeps its direction and a length the game takes.
        /// </summary>
        private static void JoinDeadEnds(IReadOnlyList<RoadSubmission> pieces, double[] width, Result result, IReadOnlyDictionary<string, RoadType> types, Func<double, double, double>? ground, GroundCrossings.Grid crossings)
        {
            var arms = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            var at = new Dictionary<string, RoadPoint>(StringComparer.Ordinal);
            var height = new Dictionary<string, double>(StringComparer.Ordinal);
            for (int i = 0; i < pieces.Count; i++)
            {
                RoadSubmission s = pieces[i];
                foreach (bool start in new[] { true, false })
                {
                    string id = start ? s.StartEndpoint : s.EndEndpoint;
                    if (!arms.TryGetValue(id, out var list)) arms.Add(id, list = new List<int>());
                    list.Add(i);
                    at[id] = start ? s.Start : s.End;
                    height[id] = Height(s, start ? 0d : 1d);
                }
            }
            var cells = new Dictionary<(long, long), List<string>>();
            foreach (var p in at)
            {
                var key = ((long)Math.Floor(p.Value.X / 16d), (long)Math.Floor(p.Value.Z / 16d));
                if (!cells.TryGetValue(key, out var list)) cells.Add(key, list = new List<string>());
                list.Add(p.Key);
            }
            double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
            var targets = new HashSet<string>(StringComparer.Ordinal);
            var gone = new HashSet<string>(StringComparer.Ordinal);
            foreach (var end in arms.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                if (end.Value.Count != 1 || targets.Contains(end.Key) || end.Key.StartsWith(MapEdge, StringComparison.Ordinal)) continue;
                RoadSubmission s = pieces[end.Value[0]];
                // Ground roads only: a bridge's or tunnel's end has a height planned for where it is.
                if (s.Level != 0) continue;
                bool isStart = s.StartEndpoint == end.Key;
                string other = isStart ? s.EndEndpoint : s.StartEndpoint;
                if (other == end.Key) continue;
                RoadPoint here = at[end.Key], back = at[other];
                string? best = null;
                double bestDistance = double.MaxValue;
                var cell = ((long)Math.Floor(here.X / 16d), (long)Math.Floor(here.Z / 16d));
                for (long dx = -1; dx <= 1; dx++)
                    for (long dz = -1; dz <= 1; dz++)
                    {
                        if (!cells.TryGetValue((cell.Item1 + dx, cell.Item2 + dz), out var near)) continue;
                        foreach (string t in near)
                        {
                            if (t == end.Key || t == other || gone.Contains(t) || Math.Abs(height[t] - height[end.Key]) > 2d || arms[t].Any(j => pieces[j].Level != 0)) continue;
                            RoadPoint there = at[t];
                            double distance = Distance(here, there);
                            double reach = SnapMetres;
                            foreach (int j in arms[t]) reach = Math.Max(reach, Math.Min(SurfaceReachMetres, width[j] / 2d + 1d));
                            if (distance > reach || distance > bestDistance || (distance == bestDistance && string.CompareOrdinal(t, best) > 0)) continue;
                            double toThere = Distance(back, there), toHere = Distance(back, here);
                            if (toThere < 8d || toHere < 0.01d) continue;
                            double cos = ((there.X - back.X) * (here.X - back.X) + (there.Z - back.Z) * (here.Z - back.Z)) / (toThere * toHere);
                            if (cos < 0.87d) continue;
                            best = t; bestDistance = distance;
                        }
                    }
                if (best == null) continue;
                RoadPoint to = at[best];
                double moveX = to.X - here.X, moveZ = to.Z - here.Z;
                // Joined, both roads meet another: each must be as long as the game wants of a road at a junction.
                if (arms[best].Any(j => RoadsFinish.LengthOf(pieces[j]) < Minimum(pieces[j], types, true))) continue;
                (string StartId, string EndId, RoadPoint Start, RoadPoint C1, RoadPoint C2, RoadPoint End, double Fitted) was = (s.StartEndpoint, s.EndEndpoint, s.Start, s.Control1, s.Control2, s.End, s.FittedLengthMetres);
                (double StartHeight, double EndHeight) heights = (s.StartHeightMetres, s.EndHeightMetres);
                // It stands at the height of the road it joins there.
                RoadSubmission joined = pieces[arms[best][0]];
                double there0 = joined.StartEndpoint == best ? joined.StartHeightMetres : joined.EndHeightMetres;
                double bendBefore = Math.Min(Radius(s), HalfWidth(s, types));
                var crossed = new HashSet<RoadSubmission>(crossings.Hits(s).Select(hit => hit.Other));
                crossings.Remove(s);
                if (isStart)
                {
                    s.StartEndpoint = best; s.Start = to; s.StartHeightMetres = there0;
                    s.Control1 = new RoadPoint(s.Control1.X + moveX, s.Control1.Z + moveZ);
                }
                else
                {
                    s.EndEndpoint = best; s.End = to; s.EndHeightMetres = there0;
                    s.Control2 = new RoadPoint(s.Control2.X + moveX, s.Control2.Z + moveZ);
                }
                s.FittedLengthMetres = double.NaN;
                if (RoadsFinish.LengthOf(s) < Minimum(s, types, true) || Radius(s) < bendBefore - 1e-6
                    || crossings.Hits(s).Any(hit => !crossed.Contains(hit.Other)))
                {
                    s.StartEndpoint = was.StartId; s.EndEndpoint = was.EndId; s.Start = was.Start; s.Control1 = was.C1; s.Control2 = was.C2; s.End = was.End;
                    s.FittedLengthMetres = was.Fitted; s.StartHeightMetres = heights.StartHeight; s.EndHeightMetres = heights.EndHeight;
                    crossings.Add(s);
                    continue;
                }
                crossings.Add(s);
                Recut(s, end.Value[0], ground);
                targets.Add(best);
                gone.Add(end.Key);
                arms[best].Add(end.Value[0]);
                result.DeadEndsJoined++;
                result.FurthestJoinMetres = Math.Max(result.FurthestJoinMetres, bestDistance);
                result.Joined.Add(s.Feature);
            }
        }
    }
}
