using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    public static partial class ParkingAisles
    {
        private const double SidewaysLimit = 10d;
        private const double StreetSlideLimit = 20d;
        private const double GridAngle = 8d * Math.PI / 180d;
        private const double StraightTolerance = 0.6d;
        private const double OnLine = 0.001d;

        private static void Straighten(ParkingAreas areas, IReadOnlyList<RoadSubmission> roads, Net net,
            Func<RoadSubmission, bool> isAlley, IReadOnlyDictionary<string, RoadType> types, Func<RoadSubmission, GameShape.Net> nets,
            Func<double, double, double> ground, WaterPlan? water, double mapHalfWidth, List<ReportEntry> report, Action<string>? note)
        {
            var at = roads.SelectMany(s => new[] { (Id: s.StartEndpoint, Road: s), (Id: s.EndEndpoint, Road: s) })
                .GroupBy(x => x.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(x => x.Road).ToList(), StringComparer.Ordinal);
            var claimed = new HashSet<string>(StringComparer.Ordinal);
            var moved = new Dictionary<string, (RoadSubmission Road, double Distance, bool Straightened)>(StringComparer.Ordinal);
            var left = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var ownership = areas.Areas.Select(area =>
            {
                RoadPoint[] ring = Ring(area.Layout.Outline);
                return ring.Length < 3 ? Array.Empty<(RoadSubmission Road, RoadPoint[] Chord)>()
                    : net.InsidePieces(ring, isAlley).Where(x => x.Chord.Count(p => ParkingLots.Inside(ring, p)) * 2 > x.Chord.Length).ToArray();
            }).ToArray();
            var original = ownership.SelectMany(lot => lot.Select(x => x.Road)).Distinct().ToDictionary(p => p, CurvePoints);
            var owners = ownership.SelectMany((lot, i) => lot.Select(x => (x.Road, Lot: i))).ToLookup(x => x.Road, x => x.Lot);
            double widest = Math.Max(8d, types.Values.Max(t => t.WidthMeters));
            double maxSide = 0d, maxSlide = 0d;
            int runs = 0;

            for (int lotIndex = 0; lotIndex < ownership.Length; lotIndex++)
            {
                var lot = ownership[lotIndex];
                if (lot.Length == 0) continue;
                RoadPoint[] outline = Ring(areas.Areas[lotIndex].Layout.Outline);
                double axis = ParkingLots.GridDirection(lot.Select(x => (x.Road.Start, x.Road.End, Distance(x.Road.Start, x.Road.End))));
                var directions = new Dictionary<RoadSubmission, int>();
                foreach (var (road, chord) in lot)
                {
                    double angle = Math.Atan2(road.End.Z - road.Start.Z, road.End.X - road.Start.X);
                    if (owners[road].Count() != 1) Leave(road, "inside more than one lot");
                    else if (Math.Abs(Turn(angle - axis, Math.PI / 2d)) > GridAngle) Leave(road, "diagonal to its lot's grid");
                    else if (Distance(road.Start, road.End) < 0.5d || chord.Any(p => ToSegment(p, road.Start, road.End).Distance > StraightTolerance))
                        Leave(road, "a mapped bend");
                    else directions.Add(road, Math.Abs(Turn(angle - axis, Math.PI)) < Math.PI / 4d ? 0 : 1);
                }
                var remaining = new HashSet<RoadSubmission>(directions.Keys);
                foreach (RoadSubmission first in directions.Keys.OrderByDescending(p => Distance(p.Start, p.End)).ThenBy(p => p.PieceId, StringComparer.Ordinal))
                {
                    if (!remaining.Remove(first)) continue;
                    int direction = directions[first];
                    var run = new List<RoadSubmission> { first };
                    for (int i = 0; i < run.Count; i++)
                        foreach (string id in Ends(run[i]))
                        {
                            RoadSubmission[] through = at[id].Where(p => directions.TryGetValue(p, out int d) && d == direction).ToArray();
                            if (through.Length != 2) continue;
                            foreach (RoadSubmission p in through)
                                if (remaining.Remove(p)) run.Add(p);
                        }

                    double angle = axis + direction * Math.PI / 2d;
                    string? reason = Fit(run, Math.Cos(angle), Math.Sin(angle), lotIndex, outline);
                    if (reason != null)
                        foreach (RoadSubmission p in run) Leave(p, reason);
                }
            }

            string Metres(double d) => d.ToString("0.###", CultureInfo.InvariantCulture) + " m";
            foreach (var (road, d, straightened) in moved.Values)
            {
                string reason = straightened ? "straightened to its parking lot's grid, moving at most " + Metres(d) + " sideways"
                    : "adjusted at its shared junction to stay joined to a straightened parking aisle (move " + Metres(d) + ")";
                int existing = report.FindIndex(e => e.Count == 1 && e.Feature == road.Feature && e.Outcome == Outcome.Approximated);
                if (existing < 0) existing = report.FindIndex(e => e.Count == 1 && e.Feature == road.Feature && e.Outcome == Outcome.Built);
                if (existing >= 0 && report[existing].Reason.Length != 0) reason = report[existing].Reason + "; " + reason;
                var entry = new ReportEntry(Outcome.Approximated, road.Feature, reason);
                if (existing >= 0) report[existing] = entry;
                else report.Add(entry);
            }
            if (runs > 0 || left.Count > 0)
                note?.Invoke("Parking aisles straightened: " + runs + " runs; furthest sideways move " + Metres(maxSide)
                    + "; furthest slide along a street " + Metres(maxSlide));
            foreach (var reason in left)
                note?.Invoke("Parking aisle pieces left off the grid (" + reason.Key + "): " + string.Join(", ", reason.Value.OrderBy(id => id, StringComparer.Ordinal)));

            void Leave(RoadSubmission p, string reason)
            {
                if (!left.TryGetValue(reason, out HashSet<string>? ids)) left.Add(reason, ids = new HashSet<string>(StringComparer.Ordinal));
                ids.Add(p.SourceId);
            }

            string? Fit(List<RoadSubmission> run, double ux, double uz, int lotIndex, RoadPoint[] outline)
            {
                var members = new HashSet<RoadSubmission>(run);
                var joints = run.SelectMany(p => new[] { (Id: p.StartEndpoint, Point: p.Start), (Id: p.EndEndpoint, Point: p.End) })
                    .GroupBy(x => x.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Point, StringComparer.Ordinal);
                double Across(RoadPoint p) => p.Z * ux - p.X * uz;
                var ordered = joints.Values.OrderBy(p => p.X * ux + p.Z * uz).ToArray();
                RoadPoint a = ordered[0], b = ordered[ordered.Length - 1];
                if (ordered.Any(p => ToSegment(p, a, b).Distance > StraightTolerance)) return "a mapped bend";

                double offset = run.Sum(p => (Across(p.Start) + Across(p.End)) * Distance(p.Start, p.End)) / (2d * run.Sum(p => Distance(p.Start, p.End)));
                var slides = new Dictionary<string, RoadPoint>(StringComparer.Ordinal);
                var fixedEnds = new List<RoadPoint>();
                var reCut = new HashSet<RoadSubmission>();
                foreach (var joint in joints)
                {
                    string id = joint.Key;
                    RoadPoint point = joint.Value;
                    RoadSubmission[] other = at[id].Where(p => !members.Contains(p)).ToArray();
                    if (at[id].Any(p => Distance(point, EndAt(p, id)) != 0d)) return "inconsistent positions for a shared endpoint";
                    if (id.StartsWith("map-edge", StringComparison.Ordinal) || claimed.Contains(id))
                    {
                        fixedEnds.Add(point);
                        continue;
                    }
                    if (other.Length == 0) continue;
                    bool Crosses(RoadSubmission p) => Math.Abs(Across(Away(p, id)) - Across(point)) > Distance(Away(p, id), point) * 0.5d;
                    bool GroundRoad(RoadSubmission p) => p.Level == 0 && p.TramTracks == RoadTramTracks.None
                        && types.TryGetValue(p.PrefabId, out RoadType? t) && !t.Highway && t.BuildsOnGround;
                    bool Owns(RoadSubmission p) => owners[p].Count() == 1 && owners[p].First() == lotIndex;

                    // The lot owns its cross-aisle junctions. A street junction may only travel along
                    // a straight through street, keeping both street pieces on their existing course.
                    if (ParkingLots.Inside(outline, point) && other.All(p => GroundRoad(p) && Owns(p) && Crosses(p)
                        && net.Chord(p).All(q => ToSegment(q, p.Start, p.End).Distance <= StraightTolerance))) continue;
                    RoadPoint along = Away(other[0], id);
                    if (other.Length == 2 && other[0].SourceId == other[1].SourceId
                        && Dot(point, along, Away(other[1], id)) < 0d && Crosses(other[0])
                        && other.All(p => GroundRoad(p) && CurvePoints(p).All(q => DistanceToLine(q, point, along) <= OnLine)))
                    {
                        slides.Add(id, along);
                        reCut.UnionWith(other);
                    }
                    else fixedEnds.Add(point);
                }
                if (fixedEnds.Count != 0) offset = Across(fixedEnds[0]);
                if (fixedEnds.Any(p => Math.Abs(Across(p) - offset) > 1e-8)) return "fixed junctions do not line up";
                var shifts = new Dictionary<string, RoadPoint>(StringComparer.Ordinal);
                double side = 0d, slide = 0d;
                foreach (var joint in joints)
                {
                    RoadPoint p = joint.Value;
                    double d = offset - Across(p);
                    if (Math.Abs(d) <= 1e-8) continue;
                    if (slides.TryGetValue(joint.Key, out RoadPoint along))
                    {
                        RoadPoint cut = Along(p, along, d / (Across(along) - Across(p)));
                        slide = Math.Max(slide, Distance(p, cut));
                        shifts.Add(joint.Key, cut);
                    }
                    else shifts.Add(joint.Key, new RoadPoint(p.X - uz * d, p.Z + ux * d));
                }
                if (slide > StreetSlideLimit) return "would slide a junction more than 20 m";

                var changed = run.Concat(shifts.Keys.SelectMany(id => at[id])).Distinct().ToArray();
                var before = changed.ToDictionary(p => p, p => (p.Start, p.Control1, p.Control2, p.End, p.FittedLengthMetres));
                var proposal = new Dictionary<RoadSubmission, (RoadPoint Start, RoadPoint End)>();
                foreach (RoadSubmission p in changed)
                {
                    RoadPoint start = shifts.TryGetValue(p.StartEndpoint, out RoadPoint s) ? s : p.Start;
                    RoadPoint end = shifts.TryGetValue(p.EndEndpoint, out RoadPoint e) ? e : p.End;
                    if (members.Contains(p))
                    {
                        // Control point differences bound the sideways displacement over the entire Bézier.
                        side = Math.Max(side, original[p].Max(q => Math.Abs(Across(q) - offset)));
                        if (side > SidewaysLimit) return "would move an aisle more than 10 m sideways";
                    }
                    if (Distance(start, p.Start) <= 1e-8 && Distance(end, p.End) <= 1e-8
                        && (!members.Contains(p) || CurvePoints(p).All(q => Math.Abs(Across(q) - offset) <= 1e-8))) continue;
                    if (Math.Max(Math.Abs(start.X), Math.Abs(start.Z)) > mapHalfWidth || Math.Max(Math.Abs(end.X), Math.Abs(end.Z)) > mapHalfWidth)
                        return "would leave the map";
                    if ((end.X - start.X) * (p.End.X - p.Start.X) + (end.Z - start.Z) * (p.End.Z - p.Start.Z) <= 0d) return "would reverse a road piece";
                    if (Math.Abs(ground(start.X, start.Z) - ground(p.Start.X, p.Start.Z)) > RoadSpread.BedMetres
                        || Math.Abs(ground(end.X, end.Z) - ground(p.End.X, p.End.Z)) > RoadSpread.BedMetres) return "would move a road off its graded bed";
                    proposal.Add(p, (start, end));
                }
                if (proposal.Count == 0) return null;

                double travel = proposal.Max(x => Math.Max(Distance(x.Key.Start, x.Value.Start), Distance(x.Key.End, x.Value.End)));
                double reach = (proposal.Keys.Max(Width) + widest) / 2d + travel + 5d;
                var footprint = proposal.SelectMany(x => CurvePoints(x.Key).Concat(new[] { x.Value.Start, x.Value.End })).ToArray();
                RoadSubmission[] nearby = net.NearRoads(footprint, reach).Concat(proposal.Keys).Distinct().ToArray();
                Dictionary<(int, int), (bool Clash, double Gap)> clashes = Clashes();
                var dry = proposal.Keys.Where(p => !Wet(p)).ToArray();
                string[] nodes = proposal.Keys.SelectMany(Ends).Distinct(StringComparer.Ordinal).ToArray();
                var folded = new HashSet<(RoadSubmission, GameShape.Part)>(Folds());
                var minimums = proposal.Keys.ToDictionary(p => p, p => (Length: Math.Min(Minimum(p), RoadsFinish.LengthOf(p)), Radius: Math.Min(Width(p) / 2d, Radius(p))));
                var sidewaysByRoad = new Dictionary<RoadSubmission, double>();
                bool keep = false;
                try
                {
                    foreach (var change in proposal)
                    {
                        RoadSubmission p = change.Key;
                        var old = before[p];
                        (p.Start, p.End) = change.Value;
                        if (members.Contains(p) || reCut.Contains(p))
                        {
                            p.Control1 = Along(p.Start, p.End, 1d / 3d);
                            p.Control2 = Along(p.Start, p.End, 2d / 3d);
                        }
                        else
                        {
                            p.Control1 = new RoadPoint(old.Control1.X + (p.Start.X - old.Start.X), old.Control1.Z + (p.Start.Z - old.Start.Z));
                            p.Control2 = new RoadPoint(old.Control2.X + (p.End.X - old.End.X), old.Control2.Z + (p.End.Z - old.End.Z));
                        }
                        p.FittedLengthMetres = double.NaN;
                    }
                    foreach (RoadSubmission p in proposal.Keys.Where(original.ContainsKey))
                    {
                        RoadPoint[] mapped = original[p], actual = CurvePoints(p);
                        double dx = mapped[3].X - mapped[0].X, dz = mapped[3].Z - mapped[0].Z;
                        double length = Distance(mapped[0], mapped[3]);
                        if (length <= 1e-8) return "would move a road without a defined direction";
                        double sideways = mapped.Select((q, i) => Math.Abs((actual[i].Z - q.Z) * dx - (actual[i].X - q.X) * dz) / length).Max();
                        if (members.Contains(p)) sideways = Math.Max(sideways, mapped.Max(q => Math.Abs(Across(q) - offset)));
                        sidewaysByRoad.Add(p, sideways);
                        side = Math.Max(side, sideways);
                        if (side > SidewaysLimit) return "would move an aisle more than 10 m sideways";
                    }
                    if (proposal.Keys.Any(p => RoadsFinish.LengthOf(p) + 1e-8 < minimums[p].Length)) return "would shorten a road below its minimum";
                    if (proposal.Keys.Any(p => Radius(p) + 1e-6 < minimums[p].Radius)) return "would make a curve too tight";
                    if (Folds().Any(f => !folded.Contains(f))) return "would fold a road or junction";
                    if (dry.Any(Wet)) return "would move a road into water";
                    foreach (var hit in Clashes())
                    {
                        bool known = clashes.TryGetValue(hit.Key, out var old);
                        if (hit.Value.Clash && !(known && old.Clash)
                            || known && old.Gap >= RoadSpread.StackedMetres && hit.Value.Gap < RoadSpread.CrossingRoomMetres && hit.Value.Gap < old.Gap - 0.02d)
                            return "would overlap another road or reduce its clearance";
                    }
                    keep = true;
                }
                finally
                {
                    if (!keep)
                        foreach (RoadSubmission p in proposal.Keys)
                            (p.Start, p.Control1, p.Control2, p.End, p.FittedLengthMetres) = before[p];
                }
                foreach (RoadSubmission p in proposal.Keys)
                {
                    net.Refresh(p);
                    bool straightened = members.Contains(p);
                    if (straightened) claimed.UnionWith(Ends(p));
                    var old = before[p];
                    double distance = straightened ? sidewaysByRoad[p]
                        : Math.Max(Distance(old.Start, p.Start), Distance(old.End, p.End));
                    if (!moved.TryGetValue(p.SourceId, out var entry) || straightened && !entry.Straightened || entry.Straightened == straightened && entry.Distance < distance)
                        moved[p.SourceId] = (p, distance, straightened);
                }
                claimed.UnionWith(shifts.Keys);
                maxSlide = Math.Max(slide, maxSlide);
                maxSide = Math.Max(side, maxSide);
                runs++;
                return null;

                IEnumerable<(RoadSubmission, GameShape.Part)> Folds() =>
                    FoldRepair.FoldsOn(nodes, at, nets, ground).Select(f => (f.Piece, f.Part));

                Dictionary<(int, int), (bool Clash, double Gap)> Clashes() =>
                    Clearance.Overlaps(nearby, Width, ground, anchor: _ => true,
                        pairFilter: (a, b) => proposal.ContainsKey(nearby[a]) || proposal.ContainsKey(nearby[b]))
                        .ToDictionary(o => (o.A, o.B), o =>
                        {
                            var m = Clearance.Measure(o, (i, t, here) => nearby[i].Level == 0 ? here : nearby[i].HeightAt(t),
                                nearby, types, i => Clearance.Elevated(nearby[i], ground), actualUpperRange: true);
                            return (m.Gap < m.Need, m.Gap);
                        });
            }

            double Minimum(RoadSubmission p)
            {
                RoadType type = types[p.PrefabId];
                return Math.Max(p.MinimumLengthMetres, (Math.Max(type.WidthMeters / 2d, Math.Max(8d, type.MinimumEdgeLengthMeters ?? 0d)) + 0.16d)
                    * (at[p.StartEndpoint].Count > 1 || at[p.EndEndpoint].Count > 1 ? 2d : 1d));
            }
            double Width(RoadSubmission p) => types.TryGetValue(p.PrefabId, out RoadType? t) ? t.WidthMeters : 8d;
            bool Wet(RoadSubmission p) => RoadSpread.IsWet(p, Width(p), water);
        }

        private static double Radius(RoadSubmission p) => RoadCurveFit.MinimumRadius(p.Start, p.Control1, p.Control2, p.End);
        private static string[] Ends(RoadSubmission p) => new[] { p.StartEndpoint, p.EndEndpoint };
        private static RoadPoint[] CurvePoints(RoadSubmission p) => new[] { p.Start, p.Control1, p.Control2, p.End };
        private static RoadPoint EndAt(RoadSubmission p, string id) => p.StartEndpoint == id ? p.Start : p.End;
        private static RoadPoint Away(RoadSubmission p, string id) => p.StartEndpoint == id ? p.End : p.Start;
        private static double Dot(RoadPoint p, RoadPoint a, RoadPoint b) => (a.X - p.X) * (b.X - p.X) + (a.Z - p.Z) * (b.Z - p.Z);
        private static double DistanceToLine(RoadPoint p, RoadPoint a, RoadPoint b) =>
            Math.Abs((p.X - a.X) * (b.Z - a.Z) - (p.Z - a.Z) * (b.X - a.X)) / Distance(a, b);
    }
}
