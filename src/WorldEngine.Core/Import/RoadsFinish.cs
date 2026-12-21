using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The last two steps of the Roads Layer, on the cleaned-up pieces: stretches of ground-level
    /// roads running over planned water are left out (a ground road there is under water; roads
    /// marked as bridges are raised over it by <see cref="Bridges"/> and are not cut),
    /// and every piece long enough gets the shorter retry parts the Mod hands to the game if the
    /// game refuses the piece, so that a refusal costs a short stretch instead of the whole piece.
    /// </summary>
    internal static class RoadsFinish
    {
        /// <summary>Length the retry parts of a refused piece aim for. The game refused 40 m pieces at
        /// about the same rate as 70 m ones in the Davis runs of 2026-11-11, so shorter parts would
        /// only add pieces; this keeps a second refusal to the size of a pre-#64 piece.</summary>
        public const double RetryPartMeters = 50d;

        /// <summary>A part must be this much longer than the game's minimum for a road connected at both ends.</summary>
        private const double RetryPartMargin = 1.2d;

        /// <summary>Spacing of the samples that look for planned water along a piece.</summary>
        private const double WaterSampleMeters = 2d;

        /// <summary>
        /// Shorter runs over planned water are kept: the plan's water cells are 7 m, so a road along a
        /// shore clips them, and cutting it there would leave a gap with two road ends; the game
        /// judges such a road itself (it refuses one whose course lies under water).
        /// </summary>
        private const double MinimumWetRunMeters = 16d;

        public const string CrossesWaterReason = "crosses water and is not marked as a bridge";

        /// <summary>
        /// A road cut at the map edge ends this far plus its own width inside the playable area: its
        /// outline stays inside the game's bounds, and its end clear of the border.
        /// </summary>
        public const double MapEdgeMarginMetres = 2d;

        /// <summary>
        /// Plan ground (metres over sea level) under which a ground-level road in the planned sea is
        /// left out. The game refused such roads "in water" in SF (import 2026-11-12, ground -1.7 to
        /// 0.5 m); a road along the shore on higher ground stays.
        /// </summary>
        private const double SeaGroundMetres = 0.5d;

        /// <param name="ground">Plan terrain height at a point (null: flat ground at 0), for the elevations of bridge retry parts.</param>
        /// <param name="pathMinimum">The minimum and width of a piece that is not a road type (a path), or null.</param>
        /// <param name="connections">Which pieces end on the border for an outside connection instead of being cut inside the edge (null: none).</param>
        /// <param name="commonStems">Ticket-124: give ground roads leaving another at a shallow angle a common stem (<see cref="DivergeStems"/>).</param>
        public static RoadsPlan Run(RoadsPlan plan, RoadCatalogue catalogue, WaterPlan? water, List<ReportEntry> report, Func<double, double, double>? ground = null, double mapSizeMetres = 0,
            Func<RoadSubmission, (double Minimum, double Width)?>? pathMinimum = null, OutsideConnectionRule? connections = null, bool turnSharpEnds = false, bool commonStems = false,
            IReadOnlyList<WaterCrossing>? crossings = null, ChannelGiveWay? giveWay = null, bool repairFolds = false, Func<RoadSubmission, IEnumerable<RoadType>>? choices = null, Action<string>? progress = null,
            Func<RoadSubmission, bool>? keepForFolds = null, Func<RoadSubmission, bool>? surfaceStreet = null,
            Func<RoadSubmission, bool>? highway = null, Func<RoadSubmission, bool>? highwayRamp = null,
            Func<RoadSubmission, bool>? keepForStems = null, HashSet<RoadSubmission>? causeways = null,
            Func<string, RoadPoint, bool>? forkWithinSource = null, Func<RoadSubmission, RoadPoint[]>? rampCourse = null)
        {
            // Ticket #99: why a road's stretches over water were not planned as bridges, for its reason.
            Func<string, string?> waterNote = crossings == null || crossings.Count == 0 ? (f => null) : new Func<string, string?>(f => WaterCrossings.NotBridgedNote(crossings, f));
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            double Minimum(RoadSubmission s) => types.TryGetValue(s.PrefabId, out RoadType? t) ? RoadsCleanup.ConnectedMinimumMeters(t)
                : pathMinimum?.Invoke(s)?.Minimum ?? 2 * (RoadsCleanup.MinimumEdgeLengthFloorMeters + 0.16);

            double Width(RoadSubmission s) => types.TryGetValue(s.PrefabId, out RoadType? t) ? t.WidthMeters : pathMinimum?.Invoke(s)?.Width ?? 8d;
            IReadOnlyList<RoadSubmission> input = plan.Submissions;
            var border = new Dictionary<RoadSubmission, (MapBorder Border, bool AtEnd, double Extended)>();
            var leftOut = new List<ReportEntry>();
            var movedNotes = new Dictionary<string, string>(StringComparer.Ordinal);
            if (connections != null && mapSizeMetres > 0)
                input = Connect(input, connections, mapSizeMetres, Width, border, leftOut, movedNotes);
            for (int i = 0; i < report.Count && movedNotes.Count > 0; i++)
                if (report[i].Outcome != Outcome.Skipped && movedNotes.TryGetValue(report[i].Feature, out string? note))
                    report[i] = new ReportEntry(Outcome.Approximated, report[i].Feature, (report[i].Reason.Length > 0 ? report[i].Reason + "; " : string.Empty) + note, report[i].Count);
            bool IsPath(RoadSubmission s) => !types.ContainsKey(s.PrefabId) && pathMinimum?.Invoke(s) != null;
            IReadOnlyList<RoadSubmission> pieces;
            string layer = pathMinimum == null ? "Roads" : "Paths";
            using (PlanTiming.Time(layer, "finish: map edge and water"))
                pieces = Cut(input, water, mapSizeMetres, Minimum, Width, report, ground, border.ContainsKey, IsPath, waterNote, giveWay, causeways);
            if (turnSharpEnds || commonStems || repairFolds)
            {
                var turned = new Dictionary<string, string>(StringComparer.Ordinal);
                // Roads under or beside a deck keep their course: the deck's heights were planned over them.
                const double cellMetres = 64;
                var decks = new Dictionary<(int, int), List<(double MinX, double MinZ, double MaxX, double MaxZ)>>();
                foreach (var b in pieces.Where(s => s.Level != 0).Select(s => Bounds(s, Width(s))))
                    for (int x = Cell(b.MinX); x <= Cell(b.MaxX); x++)
                        for (int z = Cell(b.MinZ); z <= Cell(b.MaxZ); z++)
                        {
                            if (!decks.TryGetValue((x, z), out var cell)) decks.Add((x, z), cell = new List<(double, double, double, double)>());
                            cell.Add(b);
                        }
                int Cell(double at) => (int)Math.Floor(at / cellMetres);
                bool NearDeck(RoadSubmission s)
                {
                    var b = Bounds(s, Width(s));
                    for (int x = Cell(b.MinX); x <= Cell(b.MaxX); x++)
                        for (int z = Cell(b.MinZ); z <= Cell(b.MaxZ); z++)
                            if (decks.TryGetValue((x, z), out var cell) && cell.Any(d => d.MinX <= b.MaxX && b.MinX <= d.MaxX && d.MinZ <= b.MaxZ && b.MinZ <= d.MaxZ)) return true;
                    return false;
                }
                if (turnSharpEnds)
                {
                    // Ticket #93: ground road ends the game would fold at a sharp junction turn a little away from the road they meet.
                    var movable = new HashSet<RoadSubmission>(pieces.Where(s => s.Level == 0 && types.ContainsKey(s.PrefabId) && !border.ContainsKey(s) && !NearDeck(s) && !SurfaceStreets.IsBlock(s)));
                    pieces = ShapeRepair.Run(pieces, GameShape.Nets(catalogue), movable.Contains, turned);
                }
                if (commonStems)
                {
                    using var step = PlanTiming.Time(layer, "finish: shallow forks and stems");
                    // Ticket-124: a ground road leaving another at a shallow angle shares it for a short stem, leaving where their outlines part.
                    var stems = new Dictionary<string, string>(StringComparer.Ordinal);
                    // A road beside a deck may take a stem (it stays within its overlap with the carrier); one passing under a deck keeps its course.
                    var beneath = new HashSet<string>(pieces.SelectMany(s => s.Crossings).Select(c => c.Beneath), StringComparer.Ordinal);
                    bool MayMove(RoadSubmission s) => s.Level == 0 && types.ContainsKey(s.PrefabId) && !border.ContainsKey(s)
                        && !beneath.Contains(s.PieceId) && surfaceStreet?.Invoke(s) != true && keepForStems?.Invoke(s) != true
                        && (highway?.Invoke(s) != true || highwayRamp?.Invoke(s) == true);
                    RoadRepairWater? repairWater = ground != null && water != null && (water.HasSea || water.HasInlandWater)
                        ? new RoadRepairWater(water, ground, pieces, Width) : null;
                    pieces = DivergeStems.TrimWideForks(pieces, GameShape.Nets(catalogue), MayMove,
                        s => types.TryGetValue(s.PrefabId, out RoadType? t) && t.OneWay, Minimum,
                        s => types.TryGetValue(s.PrefabId, out RoadType? t)
                            ? NarrowerTypes(s, t, catalogue.Types.Where(n => !n.UpgradeOnly && !n.HasBuiltInTram && (n.Sidewalks ?? 2) >= (t.Sidewalks ?? 2)
                                && (!t.HasMedian || n.HasMedian) && (s.TramTracks == RoadTramTracks.None || n.TramTracks == true)
                                && (RoadTypeFamilies.Of(n) == RoadTypeFamily.Street || RoadTypeFamilies.Of(n) == RoadTypeFamily.Alley)))
                                .Select(n => n.PrefabId) : Enumerable.Empty<string>(), ground, water, stems, forkWithinSource, repairWater);
                    var movable = new HashSet<RoadSubmission>(pieces.Where(MayMove));
                    pieces = DivergeStems.Run(pieces, GameShape.Nets(catalogue), movable.Contains, s => types.TryGetValue(s.PrefabId, out RoadType? t) && t.OneWay, stems,
                        s => s.Level == 0 && types.ContainsKey(s.PrefabId) && !border.ContainsKey(s) && !SurfaceStreets.IsBlock(s)
                            && keepForStems?.Invoke(s) != true, Minimum, ground, highway, highwayRamp);
                    foreach (KeyValuePair<string, string> stem in stems)
                        turned[stem.Key] = turned.TryGetValue(stem.Key, out string? earlier) ? earlier + "; " + stem.Value : stem.Value;
                }
                if (repairFolds)
                {
                    // Ticket-125: pieces too short for the cut their junction needs run on through a plain node, or narrow.
                    var repairs = new Dictionary<string, string>(StringComparer.Ordinal);
                    var beneath = new HashSet<string>(pieces.SelectMany(s => s.Crossings).Select(c => c.Beneath), StringComparer.Ordinal);
                    bool Movable(RoadSubmission s) => types.ContainsKey(s.PrefabId) && !border.ContainsKey(s) && !beneath.Contains(s.PieceId) && keepForFolds?.Invoke(s) != true;
                    IReadOnlyList<string> Narrower(RoadSubmission s)
                    {
                        if (choices == null || !types.TryGetValue(s.PrefabId, out RoadType? now)) return Array.Empty<string>();
                        return NarrowerTypes(s, now, choices(s)).Select(t => t.PrefabId).Distinct(StringComparer.Ordinal).ToArray();
                    }
                    var counts = new FoldRepair.Counts();
                    var nets = GameShape.Nets(catalogue, FoldRepair.DefaultNodeOffsetMetres);
                    using (PlanTiming.Time(layer, "finish: junction folds"))
                        pieces = FoldRepair.Run(pieces, nets, Movable, s => types.TryGetValue(s.PrefabId, out RoadType? t) && t.OneWay, repairs,
                            Minimum, Narrower, ground, counts, surfaceStreet);
                    int HighwayRank(RoadSubmission p) => highway?.Invoke(p) == true && types.TryGetValue(p.PrefabId, out var t)
                        && t.OneWay && keepForStems?.Invoke(p) != true ? (highwayRamp?.Invoke(p) == true ? 1 : 0) : -1;
                    using (PlanTiming.Time(layer, "finish: ground junction repair"))
                        pieces = GroundJunctionRepair.Run(pieces, nets, Movable, Minimum, Narrower, ground, water, repairs, HighwayRank, rampCourse);
                    progress?.Invoke("Roads: shaped junctions the game would fold: " + counts.Joined.ToString(CultureInfo.InvariantCulture) + " pieces run on through a plain node, "
                        + counts.Moved.ToString(CultureInfo.InvariantCulture) + " plain nodes moved, " + counts.Narrowed.ToString(CultureInfo.InvariantCulture) + " pieces narrowed");
                    foreach (KeyValuePair<string, string> r in repairs)
                        turned[r.Key] = turned.TryGetValue(r.Key, out string? earlier) ? earlier + "; " + r.Value : r.Value;
                }
                for (int i = 0; i < report.Count && turned.Count > 0; i++)
                    if (report[i].Outcome != Outcome.Skipped && turned.TryGetValue(report[i].Feature, out string? note))
                        report[i] = new ReportEntry(Outcome.Approximated, report[i].Feature, (report[i].Reason.Length > 0 ? report[i].Reason + "; " : string.Empty) + note, report[i].Count);
            }
            for (int i = 0; i < pieces.Count; i++) AddRetryParts(pieces[i], i.ToString(CultureInfo.InvariantCulture), Minimum(pieces[i]), ground);
            // Each piece's own minimum: doubled where an end meets another piece; a retry part meets its neighbours.
            var ends = pieces.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).GroupBy(e => e, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            foreach (RoadSubmission s in pieces)
            {
                double connected = Minimum(s);
                s.MinimumLengthMetres = ends[s.StartEndpoint] > 1 || ends[s.EndEndpoint] > 1 ? connected : connected / 2;
            }
            var finished = new RoadsPlan(pieces, plan.JunctionsMerged, plan.DividedRoadsMerged, plan.DividedRoadsLeft, plan.BridgesPlanned, plan.BridgesSkipped, plan.TunnelsPlanned, plan.TunnelsSkipped)
            { WaterCrossings = crossings ?? Array.Empty<WaterCrossing>() };
            if (connections != null)
            {
                // The border ends still planned (water or the sea may have taken the stretch at the border).
                var planned = new List<PlannedOutsideConnection>();
                foreach (RoadSubmission s in pieces)
                    foreach ((string id, RoadPoint at) in new[] { (s.StartEndpoint, s.Start), (s.EndEndpoint, s.End) })
                    {
                        if (!id.StartsWith(OutsideConnections.EndpointPrefix, StringComparison.Ordinal)) continue;
                        var source = border.First(p => (p.Value.AtEnd ? p.Key.EndEndpoint : p.Key.StartEndpoint) == id);
                        bool oneWay = types.TryGetValue(s.PrefabId, out RoadType? t) && t.OneWay;
                        OutsideConnectionDirection direction = !oneWay ? OutsideConnectionDirection.Both : source.Value.AtEnd ? OutsideConnectionDirection.Out : OutsideConnectionDirection.In;
                        planned.Add(new PlannedOutsideConnection(connections.Kind, s.Feature, s.SourceId, id, at, source.Value.Border, direction, s.PrefabId,
                            connections.SourceClass(s), source.Value.Extended, id == s.EndEndpoint ? s.EndElevationMetres : s.StartElevationMetres));
                    }
                finished.OutsideConnections = planned;
                finished.OutsideConnectionsLeftOut = leftOut;
            }
            return finished;
        }

        // The box around a piece's control points, grown by its width.
        internal static (double MinX, double MinZ, double MaxX, double MaxZ) Bounds(RoadSubmission s, double width)
        {
            return (Math.Min(Math.Min(s.Start.X, s.End.X), Math.Min(s.Control1.X, s.Control2.X)) - width,
                Math.Min(Math.Min(s.Start.Z, s.End.Z), Math.Min(s.Control1.Z, s.Control2.Z)) - width,
                Math.Max(Math.Max(s.Start.X, s.End.X), Math.Max(s.Control1.X, s.Control2.X)) + width,
                Math.Max(Math.Max(s.Start.Z, s.End.Z), Math.Max(s.Control1.Z, s.Control2.Z)) + width);
        }

        /// <summary>Carriageways of one road this close along the same border are one connection (for the cap).</summary>
        private const double PairMetres = 80d;
        // Border ends of two roads are kept this much more than their half widths apart, each moved at most BorderShiftMetres (ticket #87).
        private const double BorderGapMetres = 0.5d;
        private const double BorderShiftMetres = 4d;

        // Candidates ending at the edge are taken to the border; the most important first, at most the cap.
        private static IReadOnlyList<RoadSubmission> Connect(IReadOnlyList<RoadSubmission> pieces, OutsideConnectionRule rule, double mapSizeMetres, Func<RoadSubmission, double> width,
            Dictionary<RoadSubmission, (MapBorder Border, bool AtEnd, double Extended)> border, List<ReportEntry> leftOut, Dictionary<string, string> movedNotes)
        {
            var made = new List<(int Index, int Rank, RoadSubmission Piece, MapBorder Border, bool AtEnd, double Extended)>();
            // Ticket 186: the rule's own rank first, then each fallback while nothing has reached the border.
            foreach (Func<RoadSubmission, int?> ranking in new[] { rule.Rank }.Concat(rule.Fallbacks))
            {
                if (made.Count > 0) break;
                for (int i = 0; i < pieces.Count; i++)
                {
                    RoadSubmission s = pieces[i];
                    int? rank = ranking(s);
                    if (rank == null) continue;
                    double limit = mapSizeMetres / 2 - width(s) - MapEdgeMarginMetres;
                    var r = OutsideConnections.ToBorder(s, mapSizeMetres, width(s), limit, i);
                    if (r.Piece != null) made.Add((i, rank.Value, r.Piece, r.Border, r.AtEnd, r.Extended));
                    else if (r.Why != null && Reach(s) > limit)
                        leftOut.Add(new ReportEntry(Outcome.Skipped, "outside connection " + s.Feature, "no outside connection: " + r.Why + "; it ends at the edge"));
                }
            }
            // Group carriageways leaving side by side; keep the cap's worth of groups, most important first.
            var groups = new List<List<int>>();
            for (int k = 0; k < made.Count; k++)
            {
                List<int>? g = groups.FirstOrDefault(gr => gr.Any(o => made[o].Border == made[k].Border && made[o].Rank == made[k].Rank
                    && Distance(End(made[o]), End(made[k])) < PairMetres));
                if (g == null) groups.Add(new List<int> { k }); else g.Add(k);
            }
            var keep = new HashSet<int>(groups.OrderBy(g => g.Min(k => made[k].Rank)).ThenBy(g => g.Min(k => made[k].Index)).Take(rule.Cap).SelectMany(g => g));
            // Track ends on one border closer than their half widths overlap and the game refuses one
            // (Davis: a single track 9 m beside a double track). The wider keeps its connection.
            var beside = new Dictionary<int, RoadSubmission>();
            if (rule.Kind == OutsideConnectionKind.Train)
            {
                var accepted = new List<int>();
                foreach (int k in keep.OrderByDescending(k => width(made[k].Piece)).ThenBy(k => made[k].Index))
                {
                    int over = accepted.FindIndex(a => made[a].Border == made[k].Border
                        && Distance(End(made[a]), End(made[k])) < (width(made[a].Piece) + width(made[k].Piece)) / 2);
                    if (over >= 0) beside[k] = made[accepted[over]].Piece; else accepted.Add(k);
                }
            }
            // Ticket #87: road ends on one border closer than their half widths overlap and the game made
            // only one of the pair (SF's Junipero Serra Boulevard, John F Foran Freeway). Both are moved
            // apart along the border, each by half of what is missing, at most BorderShiftMetres each.
            if (rule.Kind == OutsideConnectionKind.Road)
            {
                var kept = keep.OrderBy(k => made[k].Index).ToList();
                for (int x = 0; x < kept.Count; x++)
                    for (int y = x + 1; y < kept.Count; y++)
                    {
                        var a = made[kept[x]]; var b = made[kept[y]];
                        if (a.Border != b.Border) continue;
                        RoadPoint pa = End(a), pb = End(b);
                        bool alongX = a.Border == MapBorder.East || a.Border == MapBorder.West;
                        // Apart along the border line (the ends lie on it).
                        double da = alongX ? pa.Z : pa.X, db = alongX ? pb.Z : pb.X;
                        double gap = Math.Abs(da - db), need = (width(a.Piece) + width(b.Piece)) / 2 + BorderGapMetres;                        if (gap >= need || need - gap > 2 * BorderShiftMetres) continue;
                        double half = (need - gap) / 2, sign = da >= db ? 1d : -1d;
                        RoadSubmission na = OutsideConnections.Shifted(a.Piece, a.AtEnd, alongX ? 0 : sign * half, alongX ? sign * half : 0);
                        RoadSubmission nb = OutsideConnections.Shifted(b.Piece, b.AtEnd, alongX ? 0 : -sign * half, alongX ? -sign * half : 0);
                        made[kept[x]] = (a.Index, a.Rank, na, a.Border, a.AtEnd, a.Extended);
                        made[kept[y]] = (b.Index, b.Rank, nb, b.Border, b.AtEnd, b.Extended);
                        foreach ((RoadSubmission moved, RoadSubmission other) in new[] { (na, nb), (nb, na) })
                            movedNotes[moved.Feature] = "its border end was moved " + half.ToString("0.0", CultureInfo.InvariantCulture) + " m along the map edge away from "
                                + other.Feature + ", whose road surface it would overlap there (the game made only one of such a pair)";
                    }
            }
            var result = pieces.ToArray();
            for (int k = 0; k < made.Count; k++)
            {
                var m = made[k];
                if (beside.TryGetValue(k, out RoadSubmission? wider))
                {
                    leftOut.Add(new ReportEntry(Outcome.Skipped, "outside connection " + m.Piece.Feature, "no outside connection: its border end lies beside the wider "
                        + wider.Feature + ", which has one, and the two would overlap there (the game refuses one); it ends at the edge"));
                    continue;
                }
                if (!keep.Contains(k))
                {
                    leftOut.Add(new ReportEntry(Outcome.Skipped, "outside connection " + m.Piece.Feature, "no outside connection: more than " + rule.Cap.ToString(CultureInfo.InvariantCulture)
                        + " " + (rule.Kind == OutsideConnectionKind.Road ? "main roads" : "main lines") + " leave the map, and the game routes all traffic of a kind through every connection, so only the most important get one; it ends at the edge"));
                    continue;
                }
                result[m.Index] = m.Piece;
                border[m.Piece] = (m.Border, m.AtEnd, m.Extended);
            }
            return result;
        }

        private static RoadPoint End((int, int, RoadSubmission Piece, MapBorder, bool AtEnd, double) m) => m.AtEnd ? m.Piece.End : m.Piece.Start;

        private static double Reach(RoadSubmission s) => Math.Max(Math.Max(Math.Abs(s.Start.X), Math.Abs(s.Start.Z)), Math.Max(Math.Abs(s.End.X), Math.Abs(s.End.Z)));

        // Why a sample of a piece is left out, by priority.
        private enum Out { None, Edge, Sea, Shore, Water, Trim }

        // Cuts each piece at the edge of the playable area (every level: the game refuses any part of
        // a road beyond it) and, at ground level, at the sea where the ground is below sea level and
        // at planned water: the stretches left long enough for the game stay (a cut end is a new road
        // end), the rest is left out and the road's report entry says so.
        private static IReadOnlyList<RoadSubmission> Cut(IReadOnlyList<RoadSubmission> pieces, WaterPlan? water, double mapSizeMetres,
            Func<RoadSubmission, double> minimum, Func<RoadSubmission, double> width, List<ReportEntry> report, Func<double, double, double>? ground,
            Func<RoadSubmission, bool> onBorder, Func<RoadSubmission, bool> isPath, Func<string, string?> waterNote, ChannelGiveWay? giveWay, HashSet<RoadSubmission>? causeways)
        {
            var result = new List<RoadSubmission>(pieces.Count);
            var leftOut = new Dictionary<(string Feature, Out Why), double>();
            var kept = new HashSet<string>(StringComparer.Ordinal);
            CourseIndex? courses = null;
            for (int index = 0; index < pieces.Count; index++)
            {
                RoadSubmission s = pieces[index];
                // The road's outline and its end node stay inside the game's bounds (0.1 m beyond the
                // playable area, Game.Objects.ValidationHelpers.ValidateWorldBounds), clear of the border
                // where the game would look for an outside connection.
                // A piece taken to the border for an outside connection ends there (OutsideConnections.ToBorder).
                double limit = mapSizeMetres > 0 && !onBorder(s) ? mapSizeMetres / 2 - width(s) - MapEdgeMarginMetres : double.PositiveInfinity;
                // Bridges and their ramps pass over the water, tunnels under it.
                bool ground0 = s.Level == 0 && water != null;
                bool causeway = causeways?.Contains(s) == true;
                double length = LengthOf(s);
                int n = Math.Max(8, (int)Math.Ceiling(length / WaterSampleMeters));
                var why = new Out[n + 1];
                // Samples beside a stream whose channel gives way to the road (ticket-122); not on a ramp lifted off the ground.
                bool[]? given = giveWay != null && ground0 && water!.HasInlandWater && s.StartElevationMetres == 0 && s.EndElevationMetres == 0 ? new bool[n + 1] : null;
                // The ground under the road at sample k need not be raised more than the channel's give-way allows.
                bool Fits(int k)
                {
                    RoadPoint p = At(s, k / (double)n);
                    return ground == null || ChannelGiveWay.RiseAt(water!, p, width(s) / 2, ground(p.X, p.Z)) <= ChannelGiveWay.MaxRiseMetres;
                }
                bool any = false;
                for (int i = 0; i <= n; i++)
                {
                    RoadPoint p = At(s, i / (double)n);
                    if (Math.Abs(p.X) > limit || Math.Abs(p.Z) > limit) why[i] = Out.Edge;
                    else if (ground0 && IsSeaBelowLevel(s, i / (double)n, p, width(s) / 2, water!, ground)) why[i] = Out.Sea;
                    else if (ground0 && isPath(s) && IsShore(p, width(s) / 2, water!, ground)) why[i] = Out.Shore;
                    // The sea outline remains mapped. The finished fill under the causeway is above it.
                    else if (ground0 && water!.IsWaterAt(p.X, p.Z) && !(causeway && water.IsSeaAt(p.X, p.Z)
                        && ground != null && ground(p.X, p.Z) >= RoadWaterClearance.SeaClearanceMetres)) why[i] = Out.Water;
                    any |= why[i] != Out.None;
                }
                // Runs over water shorter than the minimum count as dry (sea below sea level and the
                // map edge are left out however short).
                for (int i = 0; i <= n && any;)
                {
                    if (why[i] != Out.Water) { i++; continue; }
                    int j = i;
                    while (j + 1 <= n && why[j + 1] == Out.Water) j++;
                    bool bounded = (i == 0 || why[i - 1] == Out.None) && (j == n || why[j + 1] == Out.None);
                    double span = Length(s, Math.Max(0, i - 1) / (double)n, Math.Min(n, j + 1) / (double)n);
                    if (bounded && span < MinimumWetRunMeters)
                        for (int k = i; k <= j; k++) why[k] = Out.None;
                    else if (given != null && Enumerable.Range(i, j - i + 1).All(Fits) && (courses ??= new CourseIndex(water!)).Beside(s, i, j, n) is WaterBody body)
                    {
                        // Ticket-122: along a river or creek inside the channel planned for it, never across it:
                        // the planned footprint past the stream's bank, not a crossing. The water gives way.
                        giveWay!.Add(s, i, j, n, width(s) / 2, span, body);
                        for (int k = i; k <= j; k++) { why[k] = Out.None; given![k] = true; }
                    }
                    i = j + 1;
                }
                if (given != null)
                {
                    // Ticket-122: the rest of the road beside a river or creek whose outline (not its centre line) the
                    // channel reaches: its edges reach further than its centre line. The water gives way there too.
                    double half = width(s) / 2, flat = half + ChannelGiveWay.MarginMetres;
                    WaterBody? Along(int k) => why[k] == Out.None && !given[k] && ChannelGiveWay.Touches(water!, At(s, k / (double)n), flat) && Fits(k)
                        ? (courses ??= new CourseIndex(water!)).Along(s, k, n, BesideReachMetres + flat) : null;
                    for (int k = 0; k <= n;)
                    {
                        WaterBody? body = Along(k);
                        if (body == null) { k++; continue; }
                        int e = k;
                        while (e + 1 <= n && Along(e + 1) != null) e++;
                        giveWay!.Add(s, k, e, n, half, Length(s, k / (double)n, e / (double)n), body);
                        k = e + 1;
                    }
                }
                if (why.All(w => w == Out.None)) { result.Add(s); kept.Add(s.Feature); continue; }

                // Kept runs of samples, as parameter ranges; a run touching a left-out sample stops at its last kept sample.
                int cut = 0;
                string Id(Out w) => (w == Out.Edge ? "map-edge:" : w == Out.Sea ? "sea-cut:" : w == Out.Shore ? "shore-cut:" : "water-cut:") + index.ToString(CultureInfo.InvariantCulture) + ":" + (cut++).ToString(CultureInfo.InvariantCulture);
                var lost = new Dictionary<Out, double>();
                for (int i = 0; i <= n;)
                {
                    int j = i;
                    while (j + 1 <= n && why[j + 1] == why[i]) j++;
                    double t0 = i / (double)n, t1 = j / (double)n;
                    if (why[i] != Out.None)
                    {
                        // The stretch between the last kept samples on either side.
                        double span = Length(s, Math.Max(0, i - 1) / (double)n, Math.Min(n, j + 1) / (double)n);
                        lost[why[i]] = (lost.TryGetValue(why[i], out double l) ? l : 0) + span;
                    }
                    else if (Length(s, t0, t1) >= minimum(s))
                    {
                        string startId = i == 0 ? s.StartEndpoint : Id(why[i - 1]);
                        string endId = j == n ? s.EndEndpoint : Id(why[j + 1]);
                        result.Add(Segment(s, t0, t1, startId, endId, ground));
                        kept.Add(s.Feature);
                    }
                    else
                    {
                        Out side = i > 0 ? why[i - 1] : why[Math.Min(n, j + 1)];
                        lost[side] = (lost.TryGetValue(side, out double l) ? l : 0) + Length(s, t0, t1);
                    }
                    i = j + 1;
                }
                foreach (var pair in lost) leftOut[(s.Feature, pair.Key)] = (leftOut.TryGetValue((s.Feature, pair.Key), out double l) ? l : 0) + pair.Value;
            }

            // Ticket #84: a path left without its continuation is trimmed back to its last junction.
            if (result.Any(isPath)) result = TrimDangling(pieces, result, isPath, leftOut);
            kept = new HashSet<string>(result.Select(s => s.Feature), StringComparer.Ordinal);

            var byFeature = leftOut.GroupBy(p => p.Key.Feature, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.OrderBy(p => p.Key.Why).ToArray(), StringComparer.Ordinal);
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (e.Outcome == Outcome.Skipped || !byFeature.TryGetValue(e.Feature, out var stretches)) continue;
                string earlier = e.Reason.Length > 0 ? "; " + e.Reason : string.Empty;
                string? note = stretches.Any(p => p.Key.Why == Out.Water || p.Key.Why == Out.Sea) ? waterNote(e.Feature) : null;
                string Why(Out w) => Reason(w) + ((w == Out.Water || w == Out.Sea) && note != null ? " (" + note + ")" : string.Empty);
                report[i] = kept.Contains(e.Feature)
                    ? new ReportEntry(Outcome.Approximated, e.Feature, string.Join("; ", stretches.Select(p => "a " + p.Value.ToString("0", CultureInfo.InvariantCulture) + " m stretch was left out: it " + Why(p.Key.Why))) + earlier, e.Count)
                    : new ReportEntry(Outcome.Skipped, e.Feature, "it " + string.Join(", and ", stretches.Select(p => Why(p.Key.Why))), e.Count);
            }
            return result;
        }

        /// <summary>
        /// A wet run whose road meets a river, creek or canal course at no more than this angle runs along
        /// it (the road and the stream lines weave a few metres apart), not across it. Honolulu's and
        /// Monaco's unbridged crossings met their creek at 48-87 degrees; Route de Laghet and Koali Road
        /// run along theirs at 0-34 degrees (2026-11-14 plans).
        /// </summary>
        private const double AlongDegrees = 35d;

        /// <summary>Every wet sample of a run beside a course lies within this of the course: a stream given the default 25 m channel (12.5 m either side), not a wide river whose mapped water reaches the road.</summary>
        private const double BesideReachMetres = 20d;

        internal static void DryHighwayCulverts(RoadsPlan plan, RoadCatalogue catalogue, WaterPlan water, Func<RoadSubmission, bool> highway)
        {
            if (!water.Bodies.Any(b => b.Course.Count > 1 && b.Feature.StartsWith("Stream ", StringComparison.Ordinal))) return;
            var courses = new CourseIndex(water);
            var widths = catalogue.Types.ToLookup(t => t.PrefabId, StringComparer.Ordinal);
            var wetBlocks = water.WetBlocks(RoadQuays.CellsPerBlock);
            var crossings = new List<(WaterBody Body, RoadPoint At, double Radius)>();
            foreach (RoadSubmission road in plan.Submissions)
            {
                if (!RoadWaterClearance.OnGround(road) || plan.SourceLevels.ContainsKey(road.SourceId) || !highway(road)) continue;
                double radius = (widths[road.PrefabId].FirstOrDefault()?.WidthMeters ?? 16d) / 2 + ChannelGiveWay.MarginMetres;
                int n = Math.Max(1, (int)Math.Ceiling(LengthOf(road) / (water.CellSizeMetres / 2)));
                for (int i = 0; i < n; i++)
                {
                    RoadPoint a = At(road, i / (double)n), b = At(road, (i + 1d) / n);
                    if (!water.WetBlockNear(wetBlocks, RoadQuays.CellsPerBlock, a, water.CellSizeMetres)) continue;
                    foreach (var crossing in courses.StreamCrossings(a, b))
                    {
                        if (!double.IsNaN(water.SeedSurfaceAt(crossing.At.X, crossing.At.Z)))
                            crossings.Add((crossing.Body, crossing.At, radius));
                    }
                }
            }
            foreach (var group in crossings.GroupBy(c => c.Body))
                water.EndStreamAtRoads(group.Key, group.Select(c => (c.At, c.Radius)).Distinct().ToArray());
        }

        // The river and creek courses of a water plan, by grid cell.
        private sealed class CourseIndex
        {
            private const double Grid = 64d;
            private readonly WaterPlan _water;
            private readonly Dictionary<(int, int), List<(WaterBody Body, CoursePoint A, CoursePoint B, bool First, bool Last)>> _cells = new Dictionary<(int, int), List<(WaterBody, CoursePoint, CoursePoint, bool, bool)>>();

            public CourseIndex(WaterPlan water)
            {
                _water = water;
                foreach (WaterBody b in water.Bodies)
                {
                    // Canals: their water is a mapped area (Amsterdam's quays), not a channel widened past the stream.
                    if (b.Kind != WaterBodyKind.River) continue;
                    for (int k = 0; k + 1 < b.Course.Count; k++)
                    {
                        CoursePoint a = b.Course[k], c = b.Course[k + 1];
                        for (int gx = Cell(Math.Min(a.X, c.X)); gx <= Cell(Math.Max(a.X, c.X)); gx++)
                            for (int gz = Cell(Math.Min(a.Z, c.Z)); gz <= Cell(Math.Max(a.Z, c.Z)); gz++)
                            {
                                if (!_cells.TryGetValue((gx, gz), out var list)) _cells.Add((gx, gz), list = new List<(WaterBody, CoursePoint, CoursePoint, bool, bool)>());
                                list.Add((b, a, c, k == 0, k + 2 == b.Course.Count));
                            }
                    }
                }
            }

            private static int Cell(double v) => (int)Math.Floor(v / Grid);

            private IEnumerable<(WaterBody Body, CoursePoint A, CoursePoint B, bool First, bool Last)> Near(RoadPoint p, double reach)
            {
                for (int gx = Cell(p.X - reach); gx <= Cell(p.X + reach); gx++)
                    for (int gz = Cell(p.Z - reach); gz <= Cell(p.Z + reach); gz++)
                        if (_cells.TryGetValue((gx, gz), out var list))
                            foreach (var e in list) yield return e;
            }

            public IEnumerable<(WaterBody Body, RoadPoint At)> StreamCrossings(RoadPoint p, RoadPoint q)
            {
                double rx = q.X - p.X, rz = q.Z - p.Z;
                foreach (var e in Near(p, _water.CellSizeMetres).Distinct())
                {
                    if (!e.Body.Feature.StartsWith("Stream ", StringComparison.Ordinal)) continue;
                    double cx = e.B.X - e.A.X, cz = e.B.Z - e.A.Z;
                    double cross = rx * cz - rz * cx;
                    if (Math.Abs(cross) <= Math.Sqrt((rx * rx + rz * rz) * (cx * cx + cz * cz)) * Math.Sin(AlongDegrees * Math.PI / 180d)
                        || !Intersects(p, q, e.A, e.B)) continue;
                    double t = ((e.A.X - p.X) * cz - (e.A.Z - p.Z) * cx) / cross;
                    yield return (e.Body, new RoadPoint(p.X + rx * t, p.Z + rz * t));
                }
            }

            /// <summary>
            /// The river, creek or canal a road's wet run (samples i..j of n) lies beside: every wet sample
            /// near the course, none in the sea, and the road nowhere crossing the course at more than
            /// <see cref="AlongDegrees"/> (a piece ending on the course counts as crossing there). Null for
            /// a real crossing, a lake, the sea or water no course explains.
            /// </summary>
            public WaterBody? Beside(RoadSubmission s, int i, int j, int n)
            {
                if (_cells.Count == 0) return null;
                WaterBody? body = null;
                for (int k = i; k <= j; k++)
                {
                    RoadPoint p = At(s, k / (double)n);
                    if (_water.IsSeaAt(p.X, p.Z)) return null;
                    double best = double.PositiveInfinity;
                    WaterBody? here = null;
                    bool atCourseEnd = false;
                    foreach (var e in Near(p, BesideReachMetres))
                    {
                        double d = Distance(p, e.A, e.B, out double t);
                        if (d < best) { best = d; here = e.Body; atCourseEnd = (e.First && t <= 0) || (e.Last && t >= 1); }
                    }
                    // Past the end of the course (its channel's end, at a culvert or where it meets other
                    // water) the run is not explained by a channel along the road: left out as before.
                    if (best > BesideReachMetres || atCourseEnd) return null;
                    if (k == (i + j) / 2) body = here;
                }
                int lo = Math.Max(0, i - 1), hi = Math.Min(n, j + 1);
                double sinAlong = Math.Sin(AlongDegrees * Math.PI / 180d);
                for (int k = lo; k < hi; k++)
                {
                    RoadPoint p = At(s, k / (double)n), q = At(s, (k + 1) / (double)n);
                    double rx = q.X - p.X, rz = q.Z - p.Z, rl = Math.Sqrt(rx * rx + rz * rz);
                    if (rl <= 0) continue;
                    bool atEnd = (k == 0) || (k + 1 == n);
                    foreach (var e in Near(p, BesideReachMetres))
                    {
                        double cx = e.B.X - e.A.X, cz = e.B.Z - e.A.Z, cl = Math.Sqrt(cx * cx + cz * cz);
                        if (cl <= 0) continue;
                        double sin = Math.Abs(rx * cz - rz * cx) / (rl * cl);
                        if (sin <= sinAlong) continue;
                        if (Intersects(p, q, e.A, e.B)) return null;
                        // A piece ending on the course: the crossing goes on in the next piece.
                        if (atEnd && Math.Min(k == 0 ? Distance(p, e.A, e.B) : double.PositiveInfinity, k + 1 == n ? Distance(q, e.A, e.B) : double.PositiveInfinity) < EndOnCourseMetres) return null;
                    }
                }
                return body;
            }

            /// <summary>The river or creek whose course the road at sample k (of n) runs along within reach, short of its ends, at no more than <see cref="AlongDegrees"/>; null for none.</summary>
            public WaterBody? Along(RoadSubmission s, int k, int n, double reach)
            {
                RoadPoint p = At(s, k / (double)n), a = At(s, Math.Max(0, k - 1) / (double)n), b = At(s, Math.Min(n, k + 1) / (double)n);
                double rx = b.X - a.X, rz = b.Z - a.Z, rl = Math.Sqrt(rx * rx + rz * rz);
                if (rl <= 0 || _water.IsSeaAt(p.X, p.Z)) return null;
                double best = double.PositiveInfinity;
                (WaterBody Body, CoursePoint A, CoursePoint B, bool First, bool Last) nearest = default;
                double along = 0;
                foreach (var e in Near(p, reach))
                {
                    double d = Distance(p, e.A, e.B, out double t);
                    if (d < best) { best = d; nearest = e; along = t; }
                }
                if (best > reach || (nearest.First && along <= 0) || (nearest.Last && along >= 1)) return null;
                double cx = nearest.B.X - nearest.A.X, cz = nearest.B.Z - nearest.A.Z, cl = Math.Sqrt(cx * cx + cz * cz);
                return cl > 0 && Math.Abs(rx * cz - rz * cx) / (rl * cl) <= Math.Sin(AlongDegrees * Math.PI / 180d) ? nearest.Body : null;
            }

            private const double EndOnCourseMetres = 3d;

            private static double Distance(RoadPoint p, CoursePoint a, CoursePoint b) => Distance(p, a, b, out _);

            private static double Distance(RoadPoint p, CoursePoint a, CoursePoint b, out double along)
            {
                double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
                along = l2 > 0 ? ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2 : 0;
                double t = l2 > 0 ? Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2)) : 0;
                double ex = a.X + dx * t - p.X, ez = a.Z + dz * t - p.Z;
                return Math.Sqrt(ex * ex + ez * ez);
            }

            private static bool Intersects(RoadPoint p, RoadPoint q, CoursePoint a, CoursePoint b)
            {
                double Side(double ax, double az, double bx, double bz, double cx, double cz) => (bx - ax) * (cz - az) - (bz - az) * (cx - ax);
                double d1 = Side(a.X, a.Z, b.X, b.Z, p.X, p.Z), d2 = Side(a.X, a.Z, b.X, b.Z, q.X, q.Z);
                double d3 = Side(p.X, p.Z, q.X, q.Z, a.X, a.Z), d4 = Side(p.X, p.Z, q.X, q.Z, b.X, b.Z);
                return (d1 <= 0) != (d2 <= 0) && (d3 <= 0) != (d4 <= 0);
            }
        }

        private static string Reason(Out why) => why == Out.Edge ? RoadsReport.MapEdgeReason : why == Out.Sea ? RoadsReport.SeaReason : why == Out.Shore ? ShoreReason
            : why == Out.Trim ? TrimReason : CrossesWaterReason;

        /// <summary>Why a path stretch on low ground at the sea is left out (ticket #84).</summary>
        public const string ShoreReason = "lies at the water's edge under 1 m above sea level, where the game refuses a path as in water";

        /// <summary>Why a path left without its continuation is left out (ticket #84).</summary>
        public const string TrimReason = "was left without its continuation (a stretch beyond it was left out), so it was trimmed back to the last junction";

        /// <summary>
        /// Plan ground (metres over sea level) under which a ground path within its half width +
        /// <see cref="ShoreReachMetres"/> of the planned sea is left out (ticket #84: SF Everything
        /// 2141335f, 90 of 107 such pieces refused "in water"; at 1-2 m 38%, not left out).
        /// </summary>
        private const double ShoreGroundMetres = 1.0d;

        private const double ShoreReachMetres = 6.0d;

        /// <summary>A dangling path chain longer than this back to its junction is kept as a dead end.</summary>
        private const double TrimMaximumMetres = 100d;

        // On low ground with the sea within the path's half width + the reach, in any of 8 directions.
        private static bool IsShore(RoadPoint p, double halfWidth, WaterPlan water, Func<double, double, double>? ground)
        {
            if (ground == null || !(ground(p.X, p.Z) < ShoreGroundMetres)) return false;
            if (water.IsSeaAt(p.X, p.Z)) return true;
            double r = halfWidth + ShoreReachMetres;
            for (int k = 0; k < 8; k++)
            {
                double a = k * Math.PI / 4;
                if (water.IsSeaAt(p.X + r * Math.Cos(a), p.Z + r * Math.Sin(a))) return true;
            }
            return false;
        }

        // A path end joined to a road or track (PathsLayer endpoint ids): never dangling.
        private static bool JoinsRoad(string id) => id.IndexOf(":family:", StringComparison.Ordinal) >= 0 || id.StartsWith("path-attach:", StringComparison.Ordinal);

        private static bool IsCut(string id) => id.StartsWith("sea-cut:", StringComparison.Ordinal) || id.StartsWith("water-cut:", StringComparison.Ordinal) || id.StartsWith("shore-cut:", StringComparison.Ordinal);

        // Path chains ending where a cut or a left-out piece took their continuation, back to the last
        // junction (3 or more paths) or road join, when no longer than TrimMaximumMetres.
        private static List<RoadSubmission> TrimDangling(IReadOnlyList<RoadSubmission> before, List<RoadSubmission> after, Func<RoadSubmission, bool> isPath,
            Dictionary<(string Feature, Out Why), double> leftOut)
        {
            var degreeBefore = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (RoadSubmission s in before.Where(isPath)) foreach (string id in new[] { s.StartEndpoint, s.EndEndpoint }) degreeBefore[id] = (degreeBefore.TryGetValue(id, out int n) ? n : 0) + 1;
            var at = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in after.Where(isPath))
                foreach (string id in new[] { s.StartEndpoint, s.EndEndpoint })
                {
                    if (!at.TryGetValue(id, out List<RoadSubmission>? l)) at.Add(id, l = new List<RoadSubmission>());
                    l.Add(s);
                }
            var removed = new HashSet<RoadSubmission>();
            int Degree(string id) => at.TryGetValue(id, out List<RoadSubmission>? l) ? l.Count(s => !removed.Contains(s)) : 0;
            bool Dangling(string id) => !JoinsRoad(id) && Degree(id) == 1 && (IsCut(id) || (degreeBefore.TryGetValue(id, out int b) && b > 1));
            foreach (string end in at.Keys.ToList())
            {
                if (!Dangling(end)) continue;
                var chain = new List<RoadSubmission>();
                string node = end;
                double length = 0;
                RoadSubmission? current = at[end].First(s => !removed.Contains(s));
                bool trim = false;
                while (current != null && !chain.Contains(current))
                {
                    chain.Add(current);
                    length += LengthOf(current);
                    if (length > TrimMaximumMetres) break;
                    node = current.StartEndpoint == node ? current.EndEndpoint : current.StartEndpoint;
                    int degree = Degree(node);
                    if (JoinsRoad(node) || degree >= 3 || degree == 1) { trim = true; break; }
                    RoadSubmission previous = current;
                    current = at[node].FirstOrDefault(s => s != previous && !removed.Contains(s));
                }
                if (!trim) continue;
                foreach (RoadSubmission s in chain)
                {
                    removed.Add(s);
                    leftOut[(s.Feature, Out.Trim)] = (leftOut.TryGetValue((s.Feature, Out.Trim), out double l) ? l : 0) + LengthOf(s);
                }
            }
            return removed.Count == 0 ? after : after.Where(s => !removed.Contains(s)).ToList();
        }

        // In the planned sea (under the road or either edge) with the plan ground below sea level
        // there: a pier or causeway the game would have under water.
        internal static bool IsSeaBelowLevel(RoadSubmission s, double t, RoadPoint p, double halfWidth, WaterPlan water, Func<double, double, double>? ground)
        {
            if (ground == null || !(ground(p.X, p.Z) < SeaGroundMetres)) return false;
            RoadPoint a = At(s, Math.Max(0, t - 0.01)), b = At(s, Math.Min(1, t + 0.01));
            double dx = b.X - a.X, dz = b.Z - a.Z, l = Math.Sqrt(dx * dx + dz * dz);
            double nx = l > 0 ? -dz / l * halfWidth : 0, nz = l > 0 ? dx / l * halfWidth : 0;
            return water.IsSeaAt(p.X, p.Z) || water.IsSeaAt(p.X + nx, p.Z + nz) || water.IsSeaAt(p.X - nx, p.Z - nz);
        }
        internal static IEnumerable<RoadType> NarrowerTypes(RoadSubmission piece, RoadType current, IEnumerable<RoadType> choices) =>
            choices.Where(t => t.WidthMeters < current.WidthMeters && t.OneWay == current.OneWay && t.Highway == current.Highway
                && (piece.Level != 0 || t.BuildsOnGround)
                && (piece.Level != 0 || current.IsRoadBuilder || !current.HasAsymmetricLanes
                    || t.ForwardLanes == current.ForwardLanes && t.BackwardLanes == current.BackwardLanes))
                .OrderByDescending(t => t.WidthMeters);

        // The piece cut into consecutive parts of about RetryPartMeters, by length along the curve,
        // each long enough for the game; none when the piece is too short to cut in two.
        internal static void AddRetryParts(RoadSubmission s, string index, double minimum, Func<double, double, double>? ground)
        {
            double[]? t = Cuts(s, RetryPartMeters, minimum * RetryPartMargin);
            if (t == null) return;
            int n = t.Length - 1;

            var parts = new RoadSubmission[n];
            string prefix = "retry:" + index + ":";
            for (int k = 0; k < n; k++)
                parts[k] = Segment(s, t[k], t[k + 1],
                    k == 0 ? s.StartEndpoint : prefix + k.ToString(CultureInfo.InvariantCulture),
                    k == n - 1 ? s.EndEndpoint : prefix + (k + 1).ToString(CultureInfo.InvariantCulture), ground);
            // Neighbouring parts meet at one position, bit for bit: both compute it from the same parameter.
            foreach (RoadSubmission p in parts)
            {
                p.RetryOf = s;
                p.MinimumLengthMetres = minimum;
            }
            s.RetryParts = parts;
        }

        /// <summary>
        /// Parameters cutting the piece into consecutive parts of about <paramref name="target"/>
        /// metres along the curve, each at least <paramref name="shortest"/> long; null when the piece
        /// is too short to cut in two.
        /// </summary>
        internal static double[]? Cuts(RoadSubmission s, double target, double shortest)
        {
            double length = LengthOf(s);
            int n = Math.Max(1, (int)Math.Round(length / target));
            while (n > 1 && length / n < shortest) n--;
            if (n < 2) return null;

            // Parameters at equal lengths along the curve.
            const int samples = 256;
            var along = new double[samples + 1];
            RoadPoint previous = s.Start;
            for (int i = 1; i <= samples; i++)
            {
                RoadPoint p = At(s, i / (double)samples);
                along[i] = along[i - 1] + Distance(previous, p);
                previous = p;
            }
            var t = new double[n + 1];
            t[0] = 0; t[n] = 1;
            for (int k = 1, i = 1; k < n; k++)
            {
                double goal = along[samples] * k / n;
                while (i < samples && along[i] < goal) i++;
                double f = along[i] - along[i - 1] > 1e-12 ? (goal - along[i - 1]) / (along[i] - along[i - 1]) : 0;
                t[k] = (i - 1 + f) / samples;
            }
            return t;
        }

        // The stretch of the piece's curve between parameters t0 and t1 (blossoms of the cubic), with
        // the piece's own end positions kept exactly where the stretch reaches them. A raised piece's
        // stretch keeps its straight grade: heights interpolated in t, elevations over the plan ground.
        internal static RoadSubmission Segment(RoadSubmission s, double t0, double t1, string startId, string endId, Func<double, double, double>? ground = null, string? pieceId = null)
        {
            RoadPoint a = t0 == 0 ? s.Start : Blossom(s, t0, t0, t0);
            RoadPoint d = t1 == 1 ? s.End : Blossom(s, t1, t1, t1);
            var part = new RoadSubmission(s.Feature, s.SourceId, pieceId ?? s.PieceId, s.PrefabId, startId, endId,
                a, Blossom(s, t0, t0, t1), Blossom(s, t0, t1, t1), d, s.Name, s.PredictedRefusal)
            { UnmappedCrossing = s.UnmappedCrossing, SharedStemVanillaPrefab = s.SharedStemVanillaPrefab };
            if (s.Level != 0)
            {
                part.Level = s.Level;
                part.StartHeightMetres = t0 == 0 ? s.StartHeightMetres : s.HeightAt(t0);
                part.EndHeightMetres = t1 == 1 ? s.EndHeightMetres : s.HeightAt(t1);
                part.StartElevationMetres = t0 == 0 ? s.StartElevationMetres : part.StartHeightMetres - (ground?.Invoke(a.X, a.Z) ?? 0d);
                part.EndElevationMetres = t1 == 1 ? s.EndElevationMetres : part.EndHeightMetres - (ground?.Invoke(d.X, d.Z) ?? 0d);
                // Ticket #89: a new end (cut at the map's edge or at water) of a raised piece stays on or over
                // the ground there, of a lowered piece on or under it: Monaco's Route du Haut-Cabrolles,
                // cut at the north edge on a hillside, ended its deck 10 m under the hill.
                if (ground != null)
                {
                    if (t0 != 0 && Math.Sign(part.StartElevationMetres) == -Math.Sign(s.Level))
                    {
                        part.StartElevationMetres = 0d;
                        part.StartHeightMetres = ground(a.X, a.Z);
                    }
                    if (t1 != 1 && Math.Sign(part.EndElevationMetres) == -Math.Sign(s.Level))
                    {
                        part.EndElevationMetres = 0d;
                        part.EndHeightMetres = ground(d.X, d.Z);
                    }
                }
            }
            return part;
        }

        internal static RoadPoint PointAt(RoadSubmission s, double t) => At(s, t);

        internal static double LengthOf(RoadSubmission s) => double.IsNaN(s.FittedLengthMetres)
            ? s.FittedLengthMetres = Length(s, 0, 1) : s.FittedLengthMetres;

        private static RoadPoint Blossom(RoadSubmission s, double u, double v, double w)
        {
            RoadPoint L(RoadPoint p, RoadPoint q, double t) => new RoadPoint(p.X + (q.X - p.X) * t, p.Z + (q.Z - p.Z) * t);
            RoadPoint ab = L(s.Start, s.Control1, u), bc = L(s.Control1, s.Control2, u), cd = L(s.Control2, s.End, u);
            RoadPoint abc = L(ab, bc, v), bcd = L(bc, cd, v);
            return L(abc, bcd, w);
        }

        private static RoadPoint At(RoadSubmission s, double t) => Blossom(s, t, t, t);

        internal static double Length(RoadSubmission s, double t0, double t1)
        {
            const int steps = 32;
            double length = 0;
            RoadPoint previous = At(s, t0);
            for (int i = 1; i <= steps; i++)
            {
                RoadPoint p = At(s, t0 + (t1 - t0) * i / steps);
                length += Distance(previous, p);
                previous = p;
            }
            return length;
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
    }
}
