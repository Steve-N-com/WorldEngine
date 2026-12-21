using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The Rail Layer's plan: the surface tracks handed to the game once each, the same way as
    /// roads (<see cref="RoadsPlan"/>), and how many road pieces got tram tracks.
    /// </summary>
    public sealed class RailPlan
    {
        public RailPlan(RoadsPlan tracks, int streetTramPieces, string? streetEndNote = null)
        {
            Tracks = tracks ?? throw new ArgumentNullException(nameof(tracks));
            StreetTramPieces = streetTramPieces;
            StreetEndNote = streetEndNote;
        }

        /// <summary>For the Rail Layer's report: how many tram track ends were moved onto the end of a street's tram tracks, and the ones left open near one. Null without such ends.</summary>
        public string? StreetEndNote { get; }

        /// <summary>Ticket 181: the planned track ends that no other track piece shares, true line ends counted apart.</summary>
        public TrackEndCounts? TrackEnds { get; internal set; }

        /// <summary>Ticket 181: for the report, how many track piece ends were moved along their track out of a road; null when none was in one.</summary>
        public string? ClearanceNote { get; internal set; }

        /// <summary>The track pieces; their prefabs are track types (<see cref="RoadCatalogue.Tracks"/>).</summary>
        public RoadsPlan Tracks { get; }

        /// <summary>Road pieces of the Roads plan that carry tram tracks (<see cref="RoadSubmission.TramTracks"/>).</summary>
        public int StreetTramPieces { get; }
    }

    /// <summary>
    /// Ticket 181: the planned track piece ends that no other track piece shares (an end joined to a street's tram
    /// tracks is shared). True line ends, where the mapped track ends, are counted apart from open ends where it goes on.
    /// </summary>
    public sealed class TrackEndCounts
    {
        public TrackEndCounts(int bufferStops, int lineEnds, int mapEdge, int continuesUnbuilt, int continuesBuilt)
        {
            BufferStops = bufferStops; LineEnds = lineEnds; MapEdge = mapEdge; ContinuesUnbuilt = continuesUnbuilt; ContinuesBuilt = continuesBuilt;
        }

        /// <summary>At a node tagged railway=buffer_stop.</summary>
        public int BufferStops { get; }

        /// <summary>Where the mapped track ends: the end of a way that no other railway way meets.</summary>
        public int LineEnds { get; }

        /// <summary>At the edge of the map.</summary>
        public int MapEdge { get; }

        /// <summary>The mapped track goes on only as railway not built as track (skipped, on a street, or not a track).</summary>
        public int ContinuesUnbuilt { get; }

        /// <summary>The mapped track goes on as railway built as track: an end that should have been joined.</summary>
        public int ContinuesBuilt { get; }

        public int TrueEnds => BufferStops + LineEnds + MapEdge;

        public int Open => ContinuesUnbuilt + ContinuesBuilt;

        public override string ToString() =>
            "Track ends: " + N(TrueEnds) + " true line ends (" + N(BufferStops) + " buffer stops, " + N(LineEnds) + " where the mapped track ends, " + N(MapEdge) + " at the map edge); "
            + N(Open) + " open where the mapped track goes on (" + N(ContinuesUnbuilt) + " where it goes on as railway not built as track, " + N(ContinuesBuilt) + " where it goes on as built track)";

        private static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Plans the Rail Layer from the same OpenStreetMap download as the roads: surface railway
    /// tracks and tram tracks, split where tracks join, fitted with curves and given a vanilla
    /// track type each. A tram line running along a street becomes tram tracks on that street's
    /// road; elsewhere it is a track of its own. Two single tracks side by side become one double
    /// track. Bridges and tunnels are planned by the roads' grade separation, over and under the
    /// roads already planned. Level crossings are left to the game: it joins a track to a road it
    /// crosses at ground level (CourseSplitSystem). No stations, stops, subway or metro.
    /// </summary>
    internal static class RailLayer
    {
        private const string Feature = "Rail";
        /// <summary>A tram line runs along a street when at least this share of it lies on a planned road.</summary>
        public const double StreetShare = 0.7;
        // Sampling step along tracks and roads, metres.
        private const double Step = 8d;
        // Two single tracks are one double track when they run side by side this far apart (centre to centre).
        private const double PairMinMetres = 2d, PairMaxMetres = 7d;
        private const double PairShare = 0.8;
        // A switch or crossover end of a track merged into its twin is joined to a junction of the twin this close:
        // no farther than anything may move (ticket 181; it was 30 m). Farther ends join the kept track where the two
        // stop running side by side, or stay open and are counted.
        private const double SnapMetres = 10d;
        // Short tracks between the two tracks of a double track (crossovers) are left out.
        private const double CrossoverMetres = 150d;
        private const double CellMetres = 32d;

        private enum Kind { Train, Tram }

        public static async Task<RailPlan?> PlanAsync(ImportRequest request, MapCoordinateContext context, ISourceData source, IProgress<string>? progress,
            List<ReportEntry> report, CancellationToken token, AcquiredRoads? acquired, RoadsPlan? roads, WaterPlan? water, TerrainPlan? terrain)
        {
            RoadCatalogue? catalogue = request.RoadCatalogue;
            if (catalogue == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "the game's catalogue was not available, so no track type could be chosen"));
                return null;
            }
            if (catalogue.Tracks.Count == 0)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "the game's catalogue lists no track types (an export from before tracks were listed)"));
                return null;
            }
            acquired ??= await RoadsLayer.Acquire(request, context, source, progress, token).ConfigureAwait(false);
            if (acquired.Dataset == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, acquired.Failure));
                return null;
            }
            // Roads from map tiles: the tracks come from the same tiles (ticket #86).
            bool fromTiles = acquired.Source == RoadSource.MapTiles;
            TransportDataset? railways = fromTiles ? acquired.TileRailways : acquired.Dataset;
            if (railways == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "the tracks come from OpenStreetMap, which was unavailable, and the map tiles were not read for tracks"));
                return null;
            }
            TransportDataset dataset = railways;
            int firstEntry = report.Count;
            var step = PlanTiming.Time(Feature, "choosing tracks and junctions");
            progress?.Report("Rail: choosing tracks");

            // Every way with a railway value is accounted for: a track per way, other railway features summed up.
            var selected = new Dictionary<Kind, List<TransportWay>> { [Kind.Train] = new List<TransportWay>(), [Kind.Tram] = new List<TransportWay>() };
            var notTracks = new Dictionary<string, int>(StringComparer.Ordinal);
            var levels = new Dictionary<string, int>(StringComparer.Ordinal);
            var notes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (TransportWay way in dataset.Ways.Where(w => w.Semantics.Railway.Length != 0).OrderBy(w => w.OsmWayId))
            {
                string value = way.Semantics.Railway.ToLowerInvariant();
                (Kind? kind, string? skip) = Classify(way, value, request.DetailLevel);
                if (kind == null && skip == null)
                {
                    notTracks[value] = notTracks.TryGetValue(value, out int n) ? n + 1 : 1;
                    continue;
                }
                if (skip != null)
                {
                    report.Add(new ReportEntry(Outcome.Skipped, FeatureName(way), skip));
                    continue;
                }
                selected[kind!.Value].Add(way);
                int? level = GradeLevel(way);
                if (level.HasValue) levels[RoadsLayer.SourceId(way)] = level.Value;
                if (value == "light_rail") notes[FeatureName(way)] = "light rail built as tram track";
                if (Tunnels.IsCoveredAbove(way))
                    notes[FeatureName(way)] = notes.TryGetValue(FeatureName(way), out string? note) ? note + "; " + Tunnels.CoveredAboveNote : Tunnels.CoveredAboveNote;
            }
            foreach (KeyValuePair<string, int> p in notTracks.OrderBy(p => p.Key, StringComparer.Ordinal))
                report.Add(new ReportEntry(Outcome.Skipped, "Railway " + p.Key + " features",
                    p.Value.ToString(CultureInfo.InvariantCulture) + " railway=" + p.Key + " features are not tracks (stations, stops and platforms are not built)", p.Value));

            // Per way: Built unless a later step approximates or skips it.
            var outcome = new Dictionary<string, (Outcome Outcome, List<string> Reasons)>(StringComparer.Ordinal);
            var edges = new List<Edge>();
            foreach (Kind kind in new[] { Kind.Train, Kind.Tram })
            {
                if (selected[kind].Count == 0) continue;
                CanonicalTransportGraph graph;
                long[] collapsed;
                try { graph = new TransportTopologyCompiler().Compile(RoadsLayer.AtGroundLevel(dataset, selected[kind], out collapsed), context); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    foreach (TransportWay w in selected[kind]) report.Add(new ReportEntry(Outcome.Skipped, FeatureName(w), "the track network could not be prepared: " + ex.Message));
                    continue;
                }
                token.ThrowIfCancellationRequested();
                Dictionary<long, TransportWay> ways = selected[kind].ToDictionary(w => w.OsmWayId);
                foreach (long id in collapsed) report.Add(new ReportEntry(Outcome.Skipped, FeatureName(ways[id]), "all of its points lie at one position"));
                var represented = new HashSet<long>();
                foreach (TransportGraphWayOutcome o in graph.Report.WayOutcomes)
                {
                    if (!ways.TryGetValue(o.SourceWayId, out TransportWay? way)) continue;
                    if (o.Outcome == TransportGraphCompilationOutcomeKind.OutsideAreaOfInterest) report.Add(new ReportEntry(Outcome.Skipped, FeatureName(way), "lies outside the map"));
                    else if (o.Outcome != TransportGraphCompilationOutcomeKind.Represented) report.Add(new ReportEntry(Outcome.Skipped, FeatureName(way), "the track could not be read: " + o.Reason));
                    else represented.Add(o.SourceWayId);
                }
                foreach (long id in represented.OrderBy(i => i))
                    outcome[FeatureName(ways[id])] = (Outcome.Built, new List<string>());
                foreach (TransportGraphEdge e in graph.Edges.OrderBy(e => e.StableId, StringComparer.Ordinal))
                {
                    if (!represented.Contains(e.SourceWayId) || e.Shape.Count < 2) continue;
                    TransportWay way = ways[e.SourceWayId];
                    var line = e.Shape.Select(p => Cs2(context, p.Coordinate)).ToList();
                    line[0] = Cs2(context, graph.GetNode(e.FromNodeId).Coordinate);
                    line[line.Count - 1] = Cs2(context, graph.GetNode(e.ToNodeId).Coordinate);
                    // Graph edges run the way's drawn direction; a track mapped to run against it is turned round.
                    TransportOnewayDirection direction = Direction(way);
                    bool oneWay = direction == TransportOnewayDirection.Forward || direction == TransportOnewayDirection.Reverse;
                    bool reverse = direction == TransportOnewayDirection.Reverse;
                    if (reverse) line.Reverse();
                    string from = EndpointId(kind, reverse ? e.ToNodeId : e.FromNodeId);
                    string to = EndpointId(kind, reverse ? e.FromNodeId : e.ToNodeId);
                    edges.Add(new Edge(kind, way, FeatureName(way), "rail:" + e.StableId, from, to, line, oneWay, direction != TransportOnewayDirection.Unspecified));
                }
            }
            foreach (KeyValuePair<string, string> n in notes)
                if (outcome.TryGetValue(n.Key, out var o)) { o.Reasons.Add(n.Value); outcome[n.Key] = (Outcome.Approximated, o.Reasons); }

            step.Dispose();
            step = PlanTiming.Time(Feature, "trams on streets and double tracks");
            // Tram lines along streets: tram tracks on the road.
            int streetPieces = 0;
            if (roads != null) streetPieces = OnStreets(edges, roads, catalogue, outcome);
            else if (edges.Any(e => e.Kind == Kind.Tram))
                report.Add(new ReportEntry(Outcome.Approximated, "Tram tracks on streets", "the Roads Layer is not part of this Import, so every tram line is built as a track of its own"));

            // Side by side single tracks: one double track.
            var crossings = CrossingNodes(dataset);
            var protectedNodes = BufferStops(dataset);
            protectedNodes.UnionWith(crossings);
            int pairs = Pair(edges.Where(e => e.Kind == Kind.Train && !e.Dropped).ToList(), edges, outcome, protectedNodes)
                + Pair(edges.Where(e => e.Kind == Kind.Tram && !e.Dropped && !e.OnStreet).ToList(), edges, outcome);

            // Open tram track ends just off the end of a street's tram tracks: moved onto it, so the two join.
            string? streetEnds = roads == null ? null : JoinStreetEnds(edges, roads, catalogue, outcome);

            // Ticket 181: track piece ends kept out of the roads. The game joins a track end inside a road to that road
            // (CourseSplitSystem merges it with the road's node, or splits the road there) where no level crossing is mapped.
            RoadFootprints? footprints = roads == null ? null : new RoadFootprints(roads, catalogue);
            var clearing = new Clearing();
            if (footprints != null) ClearWayEnds(edges, footprints, catalogue, crossings, levels, outcome, clearing);

            // Track types.
            var pieces = new List<RoadSubmission>();
            foreach (Edge e in edges.Where(e => !e.Dropped && !e.OnStreet))
            {
                (TrackType? type, string? note) = Choose(catalogue, e);
                if (type == null)
                {
                    Note(outcome, e.Feature, Outcome.Skipped, "no track type in the game fits a " + (e.OneWay ? "one-way " : string.Empty) + (e.Double ? "double " : "single ") + e.Kind.ToString().ToLowerInvariant() + " track");
                    continue;
                }
                if (note != null) Note(outcome, e.Feature, Outcome.Approximated, note);
                pieces.AddRange(Submit(e, type, levels.ContainsKey(RoadsLayer.SourceId(e.Way)) ? null : footprints, clearing, outcome));
            }
            report.AddRange(outcome.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new ReportEntry(p.Value.Outcome, p.Key, string.Join("; ", p.Value.Reasons.Distinct(StringComparer.Ordinal)))));
            if (fromTiles) RoadSources.MarkFromTiles(report, firstEntry, "railway ", RoadSources.TilesRailReason);

            // Grade separation and the finish, as for roads, over and under the roads planned.
            RoadCatalogue joint = Joint(catalogue);
            Func<double, double, double>? ground = terrain == null ? null : new Func<double, double, double>(terrain.HeightAt);
            var plan = new RoadsPlan(pieces);
            IReadOnlyList<RoadSubmission> beneath = roads == null ? Array.Empty<RoadSubmission>() : roads.Submissions.Where(s => s.Level == 0).ToArray();
            step.Dispose();
            using (PlanTiming.Time(Feature, "bridges and tunnels"))
                plan = Bridges.Plan(plan, levels, joint, ground, water, report, progress, beneath, GradeRules.Tracks);
            step = PlanTiming.Time(Feature, "shapes and finish");
            plan = RaisedShape.Fix(plan, joint, report);
            token.ThrowIfCancellationRequested();
            plan = RoadsFinish.Run(plan, joint, water, report, ground, request.MapSizeMetres, connections: ConnectionRule(request, selected[Kind.Train], catalogue));
            plan.ForceInvalidShape = request.ForceInvalidShape;
            plan.ForceNotEnoughClearance = request.ForceNotEnoughClearance;
            plan.SourceNote = acquired.Note;
            TrackEndCounts trackEnds = CountTrackEnds(plan, dataset, request.MapSizeMetres, out _);
            step.Dispose();
            progress?.Report("Rail: " + plan.Submissions.Count.ToString(CultureInfo.InvariantCulture) + " track pieces planned, " + pairs.ToString(CultureInfo.InvariantCulture)
                + " single tracks merged into double tracks, " + streetPieces.ToString(CultureInfo.InvariantCulture) + " road pieces with tram tracks");
            return new RailPlan(plan, streetPieces, streetEnds) { TrackEnds = trackEnds, ClearanceNote = clearing.Note() };
        }

        /// <summary>
        /// A track piece end's endpoint id: one per OpenStreetMap node and kind of track (ticket 181). The topology
        /// gives light rail (rail family) and tram (tram family) nodes ids of their own, but both are built as tram
        /// track, so a light rail way meeting a tram way at a shared node shares one endpoint.
        /// </summary>
        private static string EndpointId(Kind kind, string graphNodeId) =>
            "rail:" + (kind == Kind.Tram ? graphNodeId.Replace(":family:rail", ":family:tram") : graphNodeId);

        /// <summary>At most this many railway outside connections (a pair of single tracks side by side counts once).</summary>
        public const int OutsideConnectionCap = 8;

        // With the Outside connections Layer: train tracks of main lines (no service value) end on the border; trams, sidings and yards at the edge.
        private static OutsideConnectionRule? ConnectionRule(ImportRequest request, List<TransportWay> trains, RoadCatalogue catalogue)
        {
            if (!request.Includes(Layer.OutsideConnections)) return null;
            var main = new HashSet<string>(trains.Where(w => w.Semantics.Service.Length == 0).Select(RoadsLayer.SourceId), StringComparer.Ordinal);
            var trainTypes = new HashSet<string>(catalogue.Tracks.Where(t => t.Kind == TrackKind.Train).Select(t => t.PrefabId), StringComparer.Ordinal);
            var values = trains.GroupBy(RoadsLayer.SourceId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Semantics.Railway, StringComparer.Ordinal);
            return new OutsideConnectionRule(OutsideConnectionKind.Train,
                s => main.Contains(s.SourceId) && trainTypes.Contains(s.PrefabId) ? 0 : (int?)null,
                s => values.TryGetValue(s.SourceId, out string? v) ? v : string.Empty,
                OutsideConnectionCap);
        }

        /// <summary>
        /// What a railway way is: a train or tram track to build, or skipped with a reason (both
        /// null: not a track at all, such as a platform, counted in a summary entry).
        /// </summary>
        private static (Kind?, string?) Classify(TransportWay way, string value, DetailLevel detail)
        {
            Kind kind;
            switch (value)
            {
                case "rail": case "narrow_gauge": case "preserved": kind = Kind.Train; break;
                case "tram": case "light_rail": kind = Kind.Tram; break;
                case "subway": return (null, "subway and metro lines are not built");
                case "monorail": return (null, "the game has no monorail");
                case "funicular": return (null, "the game has no funicular");
                case "miniature": return (null, "a miniature railway is not built");
                case "abandoned": case "disused": case "construction": case "proposed": case "razed": case "dismantled": case "planned":
                    return (null, value + " track: only tracks in use are built");
                default: return (null, null);
            }
            if (Tag(way, "location") == "underground" || (way.Semantics.IsTunnel && (way.Semantics.Layer ?? 0) <= -2))
                return (null, "runs underground: underground tracks are not built");
            string service = way.Semantics.Service.ToLowerInvariant();
            if (service.Length != 0)
            {
                bool minor = service == "spur" || service == "siding";
                if (detail == DetailLevel.MainRoads || (detail == DetailLevel.Streets && !minor))
                    return (null, (service == "yard" || service == "crossover" ? "a " + service + " track" : "a " + service) + " is left out at this Detail level ("
                        + (minor ? "Streets" : "Everything") + " builds it)");
            }
            return (kind, null);
        }

        /// <summary>
        /// The direction a track is mapped to run, relative to its drawn direction: its oneway tag when it has one,
        /// else for tram and light rail its railway:preferred_direction (forward, backward, both; other values are
        /// ignored). Unspecified when neither says. Train tracks keep to oneway: a train line mapped with a preferred
        /// direction still runs both ways, and the game has a two-way single train track for it.
        /// </summary>
        internal static TransportOnewayDirection Direction(TransportWay way)
        {
            if (way.Semantics.Oneway != TransportOnewayDirection.Unspecified) return way.Semantics.Oneway;
            string value = way.Semantics.Railway.ToLowerInvariant();
            if (value != "tram" && value != "light_rail") return TransportOnewayDirection.Unspecified;
            switch (Tag(way, "railway:preferred_direction"))
            {
                case "forward": return TransportOnewayDirection.Forward;
                case "backward": return TransportOnewayDirection.Reverse;
                case "both": return TransportOnewayDirection.Bidirectional;
                default: return TransportOnewayDirection.Unspecified;
            }
        }

        // Bridges above ground, tunnels below, as RoadsLayer.GradeLevel.
        private static int? GradeLevel(TransportWay way)
        {
            int layer = way.Semantics.Layer ?? 0;
            if (way.Semantics.IsBridge) return Math.Max(1, layer);
            if (way.Semantics.IsTunnel && !Tunnels.IsCoveredAbove(way) && !string.Equals(way.Semantics.Tunnel, "building_passage", StringComparison.OrdinalIgnoreCase)) return Math.Min(-1, layer);
            if (layer < 0) return layer;
            return layer > 0 ? layer : (int?)null;
        }

        /// <summary>
        /// Ground-level tram edges of which <see cref="StreetShare"/> lies along planned roads, parallel and within
        /// the road's width: their tram tracks go on those roads, and the edge is not built as a track.
        /// </summary>
        private static int OnStreets(List<Edge> edges, RoadsPlan roads, RoadCatalogue catalogue, Dictionary<string, (Outcome Outcome, List<string> Reasons)> outcome)
        {
            var types = catalogue.Types.ToDictionary(t => t.PrefabId, StringComparer.Ordinal);
            var grid = new Dictionary<(long, long), List<(RoadSubmission Road, RoadPoint A, RoadPoint B, double Half)>>();
            foreach (RoadSubmission s in roads.Submissions.Where(s => s.Level == 0))
            {
                double half = types.TryGetValue(s.PrefabId, out RoadType? t) ? t.WidthMeters / 2d : 8d;
                List<RoadPoint> line = Sample(s.Start, s.Control1, s.Control2, s.End);
                for (int i = 0; i + 1 < line.Count; i++)
                {
                    var seg = (s, line[i], line[i + 1], half);
                    foreach ((long, long) c in Cells(line[i], line[i + 1], half + 2d))
                    {
                        if (!grid.TryGetValue(c, out var list)) grid[c] = list = new List<(RoadSubmission, RoadPoint, RoadPoint, double)>();
                        list.Add(seg);
                    }
                }
            }
            var tracks = new Dictionary<RoadSubmission, RoadTramTracks>();
            foreach (Edge e in edges.Where(e => e.Kind == Kind.Tram && !GradeLevel(e.Way).HasValue))
            {
                List<(RoadPoint P, RoadPoint Dir)> samples = Samples(e.Line);
                var hits = new List<(RoadSubmission Road, bool Forward)>();
                foreach ((RoadPoint p, RoadPoint dir) in samples)
                {
                    if (!grid.TryGetValue(Cell(p), out var list)) continue;
                    double best = double.MaxValue;
                    (RoadSubmission Road, bool Forward)? hit = null;
                    foreach ((RoadSubmission road, RoadPoint a, RoadPoint b, double half) in list)
                    {
                        double d = DistanceToSegment(p, a, b);
                        if (d > half + 1d || d >= best) continue;
                        RoadPoint rd = Unit(a, b);
                        double cos = rd.X * dir.X + rd.Z * dir.Z;
                        if (Math.Abs(cos) < 0.9) continue;
                        best = d;
                        hit = (road, cos > 0);
                    }
                    if (hit.HasValue) hits.Add(hit.Value);
                }
                if (samples.Count == 0 || hits.Count < StreetShare * samples.Count) continue;
                e.OnStreet = true;
                foreach ((RoadSubmission road, bool forward) in hits)
                {
                    RoadTramTracks side = !e.OneWay ? RoadTramTracks.Both : forward ? RoadTramTracks.Forward : RoadTramTracks.Backward;
                    tracks[road] = (tracks.TryGetValue(road, out RoadTramTracks have) ? have : RoadTramTracks.None) | side;
                }
                double share = hits.Count / (double)samples.Count;
                if (share < 0.95)
                    Note(outcome, e.Feature, Outcome.Approximated, "runs along the street: tram tracks on the road, " + Percent(1 - share) + " of it off the road is not built");
                if (!e.OneWay) Note(outcome, e.Feature, Outcome.Approximated, e.Mapped ? "a single two-way tram track along the street: tram tracks in both directions on the road"
                    : "its direction is not mapped: tram tracks in both directions on the road");
                e.Streets = hits.Select(h => h.Road).Distinct().ToList();
            }

            // The road types: kept when they carry tram tracks, else a road type like it that does.
            int pieces = 0;
            var refused = new HashSet<RoadSubmission>();
            var swapped = new Dictionary<RoadSubmission, string>();
            var customBlocks = roads.Submissions.Where(s => types.TryGetValue(s.PrefabId, out RoadType? type) && type.IsRoadBuilder)
                .ToLookup(s => s.PieceId, StringComparer.Ordinal);
            var partial = new HashSet<RoadSubmission>();
            var inTravelDirection = new HashSet<RoadSubmission>();
            foreach (KeyValuePair<RoadSubmission, RoadTramTracks> p in tracks)
            {
                RoadSubmission road = p.Key;
                if (!types.TryGetValue(road.PrefabId, out RoadType? type)) { refused.Add(road); continue; }
                // Ticket 178: a Road Builder street gets the variant of its own type with tram tracks in its
                // innermost car lanes, the same width, lanes and direction: every piece of the block carries them.
                RoadType? variant = null;
                if (type.IsRoadBuilder && !type.HasBuiltInTram)
                {
                    RoadSubmission[] block = customBlocks[road.PieceId].ToArray();
                    variant = TramVariant(catalogue, type, block.Select(b => tracks.TryGetValue(b, out RoadTramTracks t) ? t : RoadTramTracks.None));
                    if (variant != null)
                        foreach (RoadSubmission piece in block)
                        {
                            swapped[piece] = piece.PrefabId;
                            piece.PrefabId = variant.PrefabId;
                            foreach (RoadSubmission part in piece.RetryParts) part.PrefabId = variant.PrefabId;
                            if (!variant.BuiltInTramBackward && (tracks[piece] & RoadTramTracks.Backward) != 0) inTravelDirection.Add(piece);
                        }
                    else if (type.TramTracks != false && catalogue.RoadBuilderTramTypes.Any(t => t.TramVariantOf == type.PrefabId)) partial.Add(road);
                }
                if (variant == null && !type.HasBuiltInTram && type.TramTracks == false)
                {
                    RoadType? like = TramRoadLike(catalogue, type);
                    if (like == null) { refused.Add(road); continue; }
                    foreach (RoadSubmission piece in type.IsRoadBuilder ? customBlocks[road.PieceId] : new[] { road })
                    {
                        swapped[piece] = piece.PrefabId;
                        piece.PrefabId = like.PrefabId;
                        foreach (RoadSubmission part in piece.RetryParts) part.PrefabId = like.PrefabId;
                    }
                }
                road.TramTracks = p.Value;
                foreach (RoadSubmission part in road.RetryParts) part.TramTracks = p.Value;
                pieces++;
            }
            foreach (Edge e in edges.Where(e => e.OnStreet))
            {
                RoadSubmission[] on = e.Streets.Where(s => !refused.Contains(s)).ToArray();
                if (on.Length == 0)
                {
                    Note(outcome, e.Feature, Outcome.Skipped, "runs along a street whose road type cannot carry tram tracks, and no road type like it can");
                    continue;
                }
                foreach (string change in on.Where(swapped.ContainsKey).Select(s => swapped[s] + " to " + s.PrefabId).Distinct(StringComparer.Ordinal))
                    Note(outcome, e.Feature, Outcome.Approximated, "the street's road type was changed from " + change + " to carry tram tracks");
                if (on.Length < e.Streets.Count) Note(outcome, e.Feature, Outcome.Approximated, "part of it runs along a street whose road type cannot carry tram tracks: not built there");
                if (on.Any(partial.Contains))
                    Note(outcome, e.Feature, Outcome.Approximated, "part of it runs along a Road Builder street block that has tram tracks on only part of its length or in a direction its type cannot carry: "
                        + "the block keeps its type, whose lanes take no tram track");
                if (on.Any(inTravelDirection.Contains))
                    Note(outcome, e.Feature, Outcome.Approximated, "along a one-way Road Builder street the tram track runs in the street's direction only");
                string[] unknown = on.Where(s => types.TryGetValue(s.PrefabId, out RoadType? t) && t.TramTracks == null).Select(s => s.PrefabId).Distinct(StringComparer.Ordinal).ToArray();
                if (unknown.Length > 0) Note(outcome, e.Feature, Outcome.Approximated, "the catalogue does not say whether " + string.Join(", ", unknown) + " can carry tram tracks");
                Note(outcome, e.Feature, null, "tram tracks on the street (" + string.Join(", ", on.Select(s => s.PrefabId).Distinct(StringComparer.Ordinal)) + ")");
            }
            return pieces;
        }

        // The tram variant of a Road Builder street block when every piece of it carries the same tram tracks:
        // a one-way type takes them in its direction of travel (its lanes go one way), a two-way type in
        // exactly the directions mapped. Null keeps the block's type.
        private static RoadType? TramVariant(RoadCatalogue catalogue, RoadType type, IEnumerable<RoadTramTracks> block)
        {
            RoadTramTracks[] sides = block.Distinct().ToArray();
            if (sides.Length != 1 || sides[0] == RoadTramTracks.None) return null;
            bool forward = (sides[0] & RoadTramTracks.Forward) != 0, backward = (sides[0] & RoadTramTracks.Backward) != 0;
            return type.OneWay ? forward ? catalogue.TramVariant(type, true, false) : null : catalogue.TramVariant(type, forward, backward);
        }

        // A road type that carries tram tracks with the same direction and lanes, narrowest change in width first.
        private static RoadType? TramRoadLike(RoadCatalogue catalogue, RoadType type) =>
            catalogue.VanillaTypes
                .Where(t => t.TramTracks == true && !t.UpgradeOnly && t.BuildsOnGround && t.OneWay == type.OneWay && t.Highway == type.Highway
                    && t.ForwardLanes == type.ForwardLanes && t.BackwardLanes == type.BackwardLanes && RoadTypeFamilies.Of(t) == RoadTypeFamilies.Of(type))
                .OrderBy(t => Math.Abs(t.WidthMeters - type.WidthMeters)).ThenBy(t => t.PrefabId, StringComparer.Ordinal)
                .FirstOrDefault();

        /// <summary>A tram track end at most this far from the end of a street's tram tracks is moved onto it (decision of 2026-11-26).</summary>
        public const double StreetEndMetres = 10d;
        // The Mod joins an end to a node this close (RoadSubmissionSystem.NodeMatchMetres): such an end is joined already.
        private const double JoinedMetres = 0.05d;
        // A track meeting the street's tracks turning more than this does not continue them.
        private const double StreetEndTurnDegrees = 90d;

        // The end of a street's tram tracks: tram lanes leaving and arriving there along the road.
        private sealed class StreetEnd
        {
            public StreetEnd(string id, RoadPoint at, RoadPoint away, bool leaves, bool arrives) { Id = id; At = at; Away = away; Leaves = leaves; Arrives = arrives; }
            public string Id { get; }
            public RoadPoint At { get; }
            /// <summary>The road's direction leaving the end.</summary>
            public RoadPoint Away { get; }
            public bool Leaves { get; }
            public bool Arrives { get; }
            public bool LeaveTaken { get; set; }
            public bool ArriveTaken { get; set; }
        }

        /// <summary>
        /// A standalone tram track whose end is open (no other track there) within <see cref="StreetEndMetres"/>
        /// of the end of a street's tram tracks (a ground road piece end with tram lanes that no other such piece
        /// shares) gets that end moved exactly onto the road's end, so the game joins them (the Mod hands rail over
        /// without DisableMerge, and CourseSplitSystem merges a course end with the road node there). Only the
        /// track's last piece bends towards it, by no more than the end moves; nothing is added. Nearest pairs first; a street end takes one track per direction of its tram lanes,
        /// a one-way track only where it feeds a lane in its direction, and an end is not moved when its last
        /// piece would turn sharply or get too short. Returns the Layer's note, null when there is nothing to say.
        /// </summary>
        private static string? JoinStreetEnds(List<Edge> edges, RoadsPlan roads, RoadCatalogue catalogue, Dictionary<string, (Outcome Outcome, List<string> Reasons)> outcome)
        {
            var types = catalogue.Types.ToDictionary(t => t.PrefabId, StringComparer.Ordinal);
            var carrying = roads.Submissions.Where(s => s.Level == 0 && s.StartEndpoint != s.EndEndpoint)
                .Select(s => (Road: s, Lanes: TramLanes(s, types))).Where(x => x.Lanes.Forward || x.Lanes.Backward).ToList();
            var roadDegree = new Dictionary<string, int>(StringComparer.Ordinal);
            void Count(Dictionary<string, int> d, string id) => d[id] = (d.TryGetValue(id, out int n) ? n : 0) + 1;
            foreach (var x in carrying) { Count(roadDegree, x.Road.StartEndpoint); Count(roadDegree, x.Road.EndEndpoint); }
            var streetEnds = new List<StreetEnd>();
            foreach ((RoadSubmission s, (bool forward, bool backward)) in carrying)
            {
                if (roadDegree[s.StartEndpoint] == 1) streetEnds.Add(new StreetEnd(s.StartEndpoint, s.Start, Away(s.Start, s.Control1, s.Control2, s.End), forward, backward));
                if (roadDegree[s.EndEndpoint] == 1) streetEnds.Add(new StreetEnd(s.EndEndpoint, s.End, Away(s.End, s.Control2, s.Control1, s.Start), backward, forward));
            }
            if (streetEnds.Count == 0) return null;

            List<Edge> standalone = edges.Where(e => !e.Dropped && !e.OnStreet).ToList();
            var trackDegree = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (Edge e in standalone) { Count(trackDegree, e.From); Count(trackDegree, e.To); }
            var candidates = new List<(Edge Edge, bool AtStart, StreetEnd End, double D)>();
            foreach (Edge e in standalone.Where(e => e.Kind == Kind.Tram && e.From != e.To && !GradeLevel(e.Way).HasValue))
                foreach (bool atStart in new[] { true, false })
                {
                    if (trackDegree[atStart ? e.From : e.To] != 1) continue;
                    RoadPoint p = atStart ? e.Line[0] : e.Line[e.Line.Count - 1];
                    foreach (StreetEnd end in streetEnds)
                    {
                        double d = Distance(p, end.At);
                        if (d <= StreetEndMetres) candidates.Add((e, atStart, end, d));
                    }
                }

            var done = new HashSet<(Edge, bool)>();
            var refusedWhy = new Dictionary<(Edge, bool), string>();
            var moves = new List<double>();
            int joined = 0;
            foreach (var c in candidates.OrderBy(c => c.D).ThenBy(c => c.Edge.Id, StringComparer.Ordinal).ThenBy(c => c.AtStart ? 0 : 1).ThenBy(c => c.End.Id, StringComparer.Ordinal))
            {
                var key = (c.Edge, c.AtStart);
                if (done.Contains(key)) continue;
                // As built: a single two-way tram line is a one-way track type when the game has no two-way single one (Choose).
                bool oneWay = Choose(catalogue, c.Edge).Item1?.OneWay ?? (c.Edge.OneWay && !c.Edge.Double);
                // A one-way track arriving at this end feeds a tram lane leaving the street's end; one leaving it takes a lane arriving there.
                bool leave = !oneWay || !c.AtStart, arrive = !oneWay || c.AtStart;
                string id = "rail:street:" + c.End.Id;
                string? refused = null;
                List<RoadPoint>? line = null;
                if (c.D <= JoinedMetres) joined++;
                else if (oneWay && !(leave ? c.End.Leaves : c.End.Arrives)) refused = "a one-way track against the direction of the street's tram tracks";
                else if ((leave && c.End.Leaves && c.End.LeaveTaken) || (arrive && c.End.Arrives && c.End.ArriveTaken)) refused = "the street's tram tracks there already take a nearer track";
                else if ((c.AtStart ? c.Edge.To : c.Edge.From) == id) refused = "its other end goes there already";
                else refused = StreetEndShape(c.Edge, c.AtStart, c.End, catalogue, out line);
                if (refused != null)
                {
                    if (!refusedWhy.ContainsKey(key)) refusedWhy[key] = refused;
                    continue;
                }
                done.Add(key);
                if (leave && c.End.Leaves) c.End.LeaveTaken = true;
                if (arrive && c.End.Arrives) c.End.ArriveTaken = true;
                if (line == null) continue;
                c.Edge.Line.Clear();
                c.Edge.Line.AddRange(line);
                if (c.AtStart) c.Edge.From = id; else c.Edge.To = id;
                moves.Add(c.D);
                Note(outcome, c.Edge.Feature, Outcome.Approximated, "its end was moved " + c.D.ToString("0.0", CultureInfo.InvariantCulture) + " m onto the street's tram tracks");
            }

            var open = refusedWhy.Where(p => !done.Contains(p.Key)).GroupBy(p => p.Value, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
            if (moves.Count == 0 && joined == 0 && open.Count == 0) return null;
            string M(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
            return "Tram track ends at the end of a street's tram tracks: " + moves.Count.ToString(CultureInfo.InvariantCulture) + " moved onto it so the two join"
                + (moves.Count > 0 ? " (" + M(moves.Average()) + " m on average, at most " + M(moves.Max()) + " m)" : string.Empty)
                + (joined > 0 ? ", " + joined.ToString(CultureInfo.InvariantCulture) + " there already" : string.Empty)
                + (open.Count > 0 ? "; " + open.Sum(g => g.Count()).ToString(CultureInfo.InvariantCulture) + " within " + M(StreetEndMetres) + " m left open: "
                    + string.Join(", ", open.Select(g => g.Count().ToString(CultureInfo.InvariantCulture) + " " + g.Key)) : string.Empty);
        }

        // The road's tram lanes from start to end and back: a Road Builder type's own, else the tram tracks put on the road.
        private static (bool Forward, bool Backward) TramLanes(RoadSubmission road, Dictionary<string, RoadType> types)
        {
            if (!types.TryGetValue(road.PrefabId, out RoadType? type)) return (false, false);
            if (type.HasBuiltInTram) return (type.BuiltInTramForward, type.BuiltInTramBackward);
            if (type.IsRoadBuilder) return (false, false);
            return ((road.TramTracks & RoadTramTracks.Forward) != 0, (road.TramTracks & RoadTramTracks.Backward) != 0);
        }

        // The direction leaving p along a curve from p over its controls to q.
        private static RoadPoint Away(RoadPoint p, RoadPoint c1, RoadPoint c2, RoadPoint q)
        {
            foreach (RoadPoint x in new[] { c1, c2, q })
                if (Distance(p, x) > 0.01) return Unit(p, x);
            return new RoadPoint(0, 0);
        }

        // The track's line with its end moved onto the street end, or why it is not moved.
        private static string? StreetEndShape(Edge e, bool atStart, StreetEnd end, RoadCatalogue catalogue, out List<RoadPoint>? line)
        {
            line = null;
            // Inward from the end that moves.
            List<RoadPoint> inward = atStart ? e.Line.ToList() : Enumerable.Reverse(e.Line).ToList();
            TrackType? type = Choose(catalogue, e).Item1;
            if (type == null) return "no track type in the game fits it";
            // The last piece bends towards the street end: its points move by the end's move, less the further
            // along the piece they lie, and its other end stays.
            double reach = Math.Min(EndPieceLength(inward, type), e.Length);
            double dx = end.At.X - inward[0].X, dz = end.At.Z - inward[0].Z;
            var moved = new List<RoadPoint>(inward.Count) { end.At };
            double along = 0;
            for (int i = 1; i < inward.Count; i++)
            {
                along += Distance(inward[i - 1], inward[i]);
                double share = reach <= 0 ? 0 : Math.Max(0, 1 - along / reach);
                moved.Add(share == 0 ? inward[i] : new RoadPoint(inward[i].X + dx * share, inward[i].Z + dz * share));
            }
            string turns = "moving it would bend its last piece more than " + RoadCurveFit.CornerDegrees.ToString(CultureInfo.InvariantCulture) + " degrees";
            for (int i = 0; i + 1 < moved.Count; i++)
            {
                if (Distance(moved[i], moved[i + 1]) < 0.5) return "its last piece would be too short";
                if (Degrees(Unit(inward[i + 1], inward[i]), Unit(moved[i + 1], moved[i])) > RoadCurveFit.CornerDegrees) return turns;
                if (i == 0) continue;
                // No sharper corner than mapped where the points moved.
                double was = Degrees(Unit(inward[i + 1], inward[i]), Unit(inward[i], inward[i - 1])), now = Degrees(Unit(moved[i + 1], moved[i]), Unit(moved[i], moved[i - 1]));
                if (now >= RoadCurveFit.CornerDegrees && now > was + 1) return turns;
            }
            if (Degrees(Unit(moved[1], moved[0]), end.Away) > StreetEndTurnDegrees)
                return "it would meet the street's tram tracks turning more than " + StreetEndTurnDegrees.ToString(CultureInfo.InvariantCulture) + " degrees";
            double minimum = Math.Max(RoadsCleanup.MinimumEdgeLengthFloorMeters, type.MinimumEdgeLengthMeters ?? 0d);
            double was2 = EndPieceLength(inward, type), now2 = EndPieceLength(moved, type);
            if (now2 < minimum && now2 < was2) return "its last piece would be shorter than the track type's " + minimum.ToString("0.#", CultureInfo.InvariantCulture) + " m";
            if (!atStart) moved.Reverse();
            line = moved;
            return null;
        }

        // Length of the first fitted piece of a line.
        private static double EndPieceLength(List<RoadPoint> line, TrackType type)
        {
            List<RoadCurveFit.Cubic> fitted = RoadCurveFit.Fit(line, type.WidthMeters / 2d);
            if (fitted.Count == 0) return 0;
            List<RoadPoint> points = Sample(line[0], fitted[0].B, fitted[0].C, fitted[0].D);
            double length = 0;
            for (int i = 0; i + 1 < points.Count; i++) length += Distance(points[i], points[i + 1]);
            return length;
        }

        private static double Degrees(RoadPoint u, RoadPoint v) => Math.Acos(Math.Max(-1, Math.Min(1, u.X * v.X + u.Z * v.Z))) * 180 / Math.PI;

        /// <summary>
        /// Single tracks running side by side (OpenStreetMap maps each track of a double line as a
        /// way of its own) become one double track: the longer keeps its line, the other is left out
        /// and its ends join the kept track's nearest junction. Crossovers between them go.
        /// </summary>
        private static int Pair(List<Edge> edges, List<Edge> outer, Dictionary<string, (Outcome Outcome, List<string> Reasons)> outcome, HashSet<long>? protectedNodes = null)
        {
            var grid = new Dictionary<(long, long), List<(Edge Edge, RoadPoint A, RoadPoint B)>>();
            var kept = new List<Edge>();
            var twinOf = new Dictionary<Edge, Edge>();
            var covered = new Dictionary<Edge, int>();
            foreach (Edge e in edges.OrderByDescending(e => e.Length).ThenBy(e => e.Id, StringComparer.Ordinal))
            {
                List<(RoadPoint P, RoadPoint Dir)> samples = Samples(e.Line);
                var votes = new Dictionary<Edge, int>();
                foreach ((RoadPoint p, RoadPoint dir) in samples)
                {
                    if (!grid.TryGetValue(Cell(p), out var list)) continue;
                    Edge? near = null; double best = double.MaxValue;
                    foreach ((Edge k, RoadPoint a, RoadPoint b) in list)
                    {
                        double d = DistanceToSegment(p, a, b);
                        if (d < PairMinMetres || d > PairMaxMetres || d >= best) continue;
                        RoadPoint u = Unit(a, b);
                        double cos = u.X * dir.X + u.Z * dir.Z;
                        if (Math.Abs(cos) < 0.95 || !CanPair(k, e, cos > 0)) continue;
                        best = d; near = k;
                    }
                    if (near != null) votes[near] = votes.TryGetValue(near, out int n) ? n + 1 : 1;
                }
                KeyValuePair<Edge, int> top = votes.OrderByDescending(v => v.Value).ThenBy(v => v.Key.Id, StringComparer.Ordinal).FirstOrDefault();
                if (top.Key != null && samples.Count > 0 && top.Value >= PairShare * samples.Count)
                {
                    e.Dropped = true;
                    twinOf[e] = top.Key;
                    covered[top.Key] = (covered.TryGetValue(top.Key, out int c) ? c : 0) + samples.Count;
                    continue;
                }
                kept.Add(e);
                for (int i = 0; i + 1 < e.Line.Count; i++)
                    foreach ((long, long) cell in Cells(e.Line[i], e.Line[i + 1], PairMaxMetres))
                    {
                        if (!grid.TryGetValue(cell, out var list)) grid[cell] = list = new List<(Edge, RoadPoint, RoadPoint)>();
                        list.Add((e, e.Line[i], e.Line[i + 1]));
                    }
            }
            foreach (KeyValuePair<Edge, int> p in covered)
                if (p.Value >= 0.5 * Math.Max(1, Samples(p.Key.Line).Count)) p.Key.Double = true;
            // Where tracks joined through the track now left out, the kept tracks' ends are joined
            // again: an end that lost its every connection snaps to the nearest kept end close by.
            var all = new Dictionary<string, int>(StringComparer.Ordinal);
            var degree = new Dictionary<string, int>(StringComparer.Ordinal);
            void Count(Dictionary<string, int> d, string id, int by) => d[id] = (d.TryGetValue(id, out int n) ? n : 0) + by;
            foreach (Edge e in edges) { Count(all, e.From, 1); Count(all, e.To, 1); }
            foreach (Edge e in kept) { Count(degree, e.From, 1); Count(degree, e.To, 1); }
            RestoreThroughTracks();
            var ends = kept.SelectMany(e => new[] { (Id: e.From, At: e.Line[0]), (Id: e.To, At: e.Line[e.Line.Count - 1]) }).GroupBy(x => x.Id, StringComparer.Ordinal).Select(g => g.First()).ToList();
            var remap = new Dictionary<string, (string Id, RoadPoint At)>(StringComparer.Ordinal);
            bool Broken(string id) => degree[id] == 1 && all[id] >= 2;
            foreach ((string id, RoadPoint at) in ends.Where(x => Broken(x.Id)).ToList())
            {
                if (!Broken(id)) continue;
                var target = ends.Where(x => x.Id != id && !remap.ContainsKey(x.Id)).Select(x => (x.Id, x.At, D: Distance(x.At, at))).Where(x => x.D <= SnapMetres)
                    .OrderBy(x => x.D).ThenBy(x => x.Id, StringComparer.Ordinal).FirstOrDefault();
                if (target.Id == null) continue;
                remap[id] = (target.Id, target.At);
                Count(degree, id, -1); Count(degree, target.Id, 1);
            }
            foreach (Edge e in kept)
            {
                if (remap.TryGetValue(e.From, out var ra)) { e.From = ra.Id; e.Line[0] = ra.At; }
                if (remap.TryGetValue(e.To, out var rb)) { e.To = rb.Id; e.Line[e.Line.Count - 1] = rb.At; }
            }
            remap.Clear();
            int join = 0;
            // The kept track gets a junction at onK (or uses its end when that is where the join falls): the
            // junction's id and its exact position.
            (string Id, RoadPoint At) JoinOn(Edge k, RoadPoint onK, int kSeg, string id)
            {
                if (Distance(onK, k.Line[0]) < 1d) return (k.From, k.Line[0]);
                if (Distance(onK, k.Line[k.Line.Count - 1]) < 1d) return (k.To, k.Line[k.Line.Count - 1]);
                string node = "rail:join:" + (join++).ToString(CultureInfo.InvariantCulture) + ":" + id;
                var first = k.Line.Take(kSeg + 1).ToList(); first.Add(onK);
                var second = new List<RoadPoint> { onK }; second.AddRange(k.Line.Skip(kSeg + 1));
                var k1 = new Edge(k.Kind, k.Way, k.Feature, k.Id + ":a" + join.ToString(CultureInfo.InvariantCulture), k.From, node, first, k.OneWay, k.Mapped) { Double = k.Double };
                var k2 = new Edge(k.Kind, k.Way, k.Feature, k.Id + ":b" + join.ToString(CultureInfo.InvariantCulture), node, k.To, second, k.OneWay, k.Mapped) { Double = k.Double };
                k.Dropped = true;
                kept.Remove(k); kept.Add(k1); kept.Add(k2);
                edges.Add(k1); edges.Add(k2); outer.Add(k1); outer.Add(k2);
                Count(degree, node, 2); Count(all, node, 2);
                return (node, onK);
            }
            // Ticket 181: an end whose continuation was a track merged into a double track, and too far from the
            // kept track's ends to snap, gets the part of that track that does not run beside the kept track: mapped
            // track, built as a single track of its own from the end to where the two meet, and joined to the kept
            // track there (its last point moves sideways by no more than the pairing distance).
            foreach ((string id, RoadPoint _) in ends.ToList())
            {
                if (!Broken(id)) continue;
                Edge? d = twinOf.Keys.Where(x => x.From == id || x.To == id).OrderBy(x => x.Id, StringComparer.Ordinal).FirstOrDefault();
                if (d == null) continue;
                bool fromEnd = d.From == id;
                List<RoadPoint> inward = fromEnd ? d.Line.ToList() : Enumerable.Reverse(d.Line).ToList();
                (int Seg, RoadPoint At, Edge Track)? meet = null;
                for (int i = 0; i + 1 < inward.Count && meet == null; i++)
                {
                    double len = Distance(inward[i], inward[i + 1]);
                    for (double s = 0; s < len && meet == null; s += Step / 2d)
                    {
                        RoadPoint q = Lerp(inward[i], inward[i + 1], s / Math.Max(1e-9, len));
                        Edge? beside = kept.Where(x => !x.Dropped && x.Kind == d.Kind && x.From != id && x.To != id).Select(x => (Edge: x, D: Project(x.Line, q).D)).Where(x => x.D <= PairMaxMetres + 1d)
                            .OrderBy(x => x.D).ThenBy(x => x.Edge.Id, StringComparer.Ordinal).Select(x => x.Edge).FirstOrDefault();
                        if (beside != null) meet = (i, q, beside);
                    }
                }
                // An end beside the kept track already is joined to it by the pass below.
                if (meet == null || (meet.Value.Seg == 0 && Distance(meet.Value.At, inward[0]) < 1e-9)) continue;
                (int kSeg, RoadPoint onK, double _) = Project(meet.Value.Track.Line, meet.Value.At);
                var tail = inward.Take(meet.Value.Seg + 1).ToList();
                double tailLength = 0;
                for (int i = 0; i + 1 < tail.Count; i++) tailLength += Distance(tail[i], tail[i + 1]);
                if (tailLength + Distance(tail[tail.Count - 1], onK) < 2d) continue;
                (string node, RoadPoint nodeAt) = JoinOn(meet.Value.Track, onK, kSeg, id);
                if (node == id) continue;
                tail.Add(nodeAt);
                if (!fromEnd) tail.Reverse();
                var own = new Edge(d.Kind, d.Way, d.Feature, d.Id + ":tail", fromEnd ? id : node, fromEnd ? node : id, tail, d.OneWay, d.Mapped);
                kept.Add(own); edges.Add(own); outer.Add(own);
                Count(degree, id, 1); Count(degree, node, 1); Count(all, node, 1);
                Note(outcome, d.Feature, Outcome.Approximated, "where it leaves the track beside it, it is built as a track of its own joined to the double track");
            }
            // An end still open beside a kept track (each track of a line kept where the other was left
            // out) stops where the two stop running side by side and joins the kept track there.
            foreach (Edge e in kept.ToList())
                foreach (bool atStart in new[] { true, false })
                {
                    if (e.Dropped) break;
                    string id = atStart ? e.From : e.To;
                    if (!Broken(id)) continue;
                    RoadPoint p = atStart ? e.Line[0] : e.Line[e.Line.Count - 1];
                    Edge? k = kept.Where(x => x != e && !x.Dropped).Select(x => (Edge: x, D: Project(x.Line, p).D)).Where(x => x.D <= PairMaxMetres + 1d)
                        .OrderBy(x => x.D).Select(x => x.Edge).FirstOrDefault();
                    if (k == null) continue;
                    List<RoadPoint> inward = atStart ? e.Line.ToList() : Enumerable.Reverse(e.Line).ToList();
                    (int seg, RoadPoint at)? stop = null;
                    RoadPoint lastNear = inward[0];
                    int lastSeg = 0;
                    for (int i = 0; i + 1 < inward.Count && stop == null; i++)
                    {
                        double len = Distance(inward[i], inward[i + 1]);
                        for (double s = 0; s < len; s += Step / 2d)
                        {
                            RoadPoint q = Lerp(inward[i], inward[i + 1], s / Math.Max(1e-9, len));
                            if (Project(k.Line, q).D > PairMaxMetres + 1d) { stop = (lastSeg, lastNear); break; }
                            lastNear = q; lastSeg = i;
                        }
                    }
                    if (stop == null)
                    {
                        // All of it runs beside the kept track: one double track with it, unless the two run the same way.
                        if (!CanPair(k, e, SameWay(e, k))) continue;
                        e.Dropped = true;
                        Count(degree, e.From, -1); Count(degree, e.To, -1);
                        k.Double = true;
                        Note(outcome, e.Feature, Outcome.Approximated, "runs beside another track: built as one double track with it");
                        continue;
                    }
                    (int kSeg, RoadPoint onK, double _) = Project(k.Line, stop.Value.at);
                    if (inward.Skip(stop.Value.seg + 1).Count() < 1) continue;
                    (string node, RoadPoint nodeAt) = JoinOn(k, onK, kSeg, id);
                    // At the join's exact position: equal endpoint ids carry equal positions.
                    var trimmed = new List<RoadPoint> { nodeAt };
                    trimmed.AddRange(inward.Skip(stop.Value.seg + 1));
                    if (!atStart) trimmed.Reverse();
                    e.Line.Clear(); e.Line.AddRange(trimmed);
                    Count(degree, id, -1); Count(degree, node, 1); Count(all, node, 1);
                    if (atStart) e.From = node; else e.To = node;
                    Note(outcome, e.Feature, Outcome.Approximated, "joined to the track beside it where the two stop running side by side");
                }
            foreach (Edge e in kept)
            {
                if (remap.TryGetValue(e.From, out var ra)) { e.From = ra.Id; e.Line[0] = ra.At; }
                if (remap.TryGetValue(e.To, out var rb)) { e.To = rb.Id; e.Line[e.Line.Count - 1] = rb.At; }
                bool open = (degree.TryGetValue(e.From, out int df) && df == 1 && all.TryGetValue(e.From, out int af) && af >= 2)
                    || (degree.TryGetValue(e.To, out int dt) && dt == 1 && all.TryGetValue(e.To, out int at) && at >= 2);
                if (e.From == e.To || (open && !e.Double && e.Length <= CrossoverMetres && twinOf.Values.Any(t => t.Double && Near(t, e))))
                {
                    // Between the two tracks of the double track: a crossover.
                    e.Dropped = true;
                    Note(outcome, e.Feature, Outcome.Approximated, "a crossover between the two tracks of a double track is left out");
                }
            }
            // Removing a crossover can expose another loose end.
            if (protectedNodes != null)
            {
                degree.Clear();
                foreach (Edge e in kept.Where(e => !e.Dropped)) { Count(degree, e.From, 1); Count(degree, e.To, 1); }
                RestoreThroughTracks();
            }
            foreach (var pair in twinOf)
                if (pair.Value.Kind == Kind.Tram && pair.Value.Double) (pair.Value.Twins ??= new List<List<RoadPoint>>()).Add(pair.Key.Line);
            foreach (Edge e in twinOf.Keys) Note(outcome, e.Feature, Outcome.Approximated, "runs beside another track: built as one double track with it");
            // A way whose every piece went is not built.
            foreach (IGrouping<string, Edge> g in edges.GroupBy(e => e.Feature, StringComparer.Ordinal))
                if (g.All(e => e.Dropped) && !g.Any(twinOf.ContainsKey))
                    Note(outcome, g.Key, Outcome.Skipped, "a crossover between the two tracks of a double track, left out");
            return twinOf.Count;

            // Pairing can take just the few metres between switches out of a continuous train line.
            // Follow that very way before trying any nearby track. Absorb the short part at its loose
            // end so the surviving switch keeps its mapped position and no tiny track piece is needed.
            void RestoreThroughTracks()
            {
                if (protectedNodes == null) return;
                var byWay = kept.Where(e => !e.Dropped).ToLookup(e => e.Way);
                var restored = new List<Edge>();
                foreach (Edge gap in twinOf.Keys)
                {
                    if (gap.Length >= ClearMinimumPieceMetres || gap.From == gap.To
                        || !degree.TryGetValue(gap.From, out int from) || !degree.TryGetValue(gap.To, out int to)
                        || Math.Min(from, to) != 1 || Math.Max(from, to) < 2) continue;
                    string loose = from == 1 ? gap.From : gap.To;
                    if (!(OsmNode(loose) is long node) || protectedNodes.Contains(node)) continue;
                    var line = byWay[gap.Way];
                    Edge? left = line.FirstOrDefault(e => e.To == gap.From);
                    Edge? right = line.FirstOrDefault(e => e.From == gap.To);
                    if (left == null || right == null || left == right || left.From == gap.To || right.To == gap.From) continue;
                    if (from == 1)
                    {
                        left.Line.AddRange(gap.Line.Skip(1));
                        left.To = gap.To;
                    }
                    else
                    {
                        right.Line.InsertRange(0, gap.Line.Take(gap.Line.Count - 1));
                        right.From = gap.From;
                    }
                    Count(degree, loose, -1);
                    Count(degree, from == 1 ? gap.To : gap.From, 1);
                    restored.Add(gap);
                    Note(outcome, gap.Feature, Outcome.Approximated, "a short section between paired tracks continues along the mapped line to its switch");
                }
                foreach (Edge gap in restored) twinOf.Remove(gap);
            }
        }

        /// <summary>
        /// Two single tracks side by side, their lines running the same way or not, can be one double track (which
        /// runs both ways): two one-way tracks only when they run opposite ways. A one-way tram track pairs with a
        /// tram track that may run either way (the game has no two-way single tram track, so that one would be
        /// built one-way as drawn); a one-way train track only with another one-way one, as before.
        /// </summary>
        private static bool CanPair(Edge a, Edge b, bool sameWay)
        {
            if (a.OneWay && b.OneWay) return !sameWay;
            return a.OneWay == b.OneWay || (a.Kind == Kind.Tram && b.Kind == Kind.Tram);
        }

        // The edge's line runs mostly the same way as the track beside it.
        private static bool SameWay(Edge e, Edge track)
        {
            double sum = 0;
            foreach ((RoadPoint p, RoadPoint dir) in Samples(e.Line))
            {
                (int seg, _, double d) = Project(track.Line, p);
                if (d > PairMaxMetres + 1d || seg + 1 >= track.Line.Count) continue;
                RoadPoint u = Unit(track.Line[seg], track.Line[seg + 1]);
                sum += u.X * dir.X + u.Z * dir.Z;
            }
            return sum > 0;
        }

        // An end of the edge lies on the double track (within the distance of its second track).
        private static bool Near(Edge track, Edge e)
        {
            foreach (RoadPoint p in new[] { e.Line[0], e.Line[e.Line.Count - 1] })
                for (int i = 0; i + 1 < track.Line.Count; i++)
                    if (DistanceToSegment(p, track.Line[i], track.Line[i + 1]) <= PairMaxMetres + 1d) return true;
            return false;
        }

        // The track type for an edge: as many tracks and the direction the data says, else the nearest the game has.
        private static (TrackType?, string?) Choose(RoadCatalogue catalogue, Edge e)
        {
            TrackKind kind = e.Kind == Kind.Train ? TrackKind.Train : TrackKind.Tram;
            TrackType[] usable = catalogue.Tracks.Where(t => t.Kind == kind && t.BuildsOnGround && !t.UpgradeOnly && t.Tracks.HasValue).ToArray();
            int tracks = e.Double ? 2 : 1;
            bool oneWay = e.OneWay && !e.Double;
            TrackType? exact = usable.Where(t => t.Tracks == tracks && t.OneWay == oneWay).OrderBy(t => t.WidthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal).FirstOrDefault();
            if (exact != null) return (exact, null);
            TrackType? sameCount = usable.Where(t => t.Tracks == tracks).OrderBy(t => t.WidthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal).FirstOrDefault();
            // Without a mapped direction a single track built one-way runs as drawn.
            if (sameCount != null) return (sameCount, (oneWay ? "built two-way: " : e.Mapped || e.Double ? "built one-way: " : "its direction is not mapped: built one-way as drawn, ")
                + "the game has no " + (oneWay ? "one-way " : "two-way ") + (e.Double ? "double " : "single ") + kind.ToString().ToLowerInvariant() + " track");
            TrackType? any = usable.OrderBy(t => Math.Abs(t.Tracks!.Value - tracks)).ThenBy(t => t.OneWay == oneWay ? 0 : 1).ThenBy(t => t.PrefabId, StringComparer.Ordinal).FirstOrDefault();
            return any == null ? (null, null) : (any, "built as " + any.PrefabId + ": the game has no " + (e.Double ? "double " : "single ") + kind.ToString().ToLowerInvariant() + " track");
        }

        private static IEnumerable<RoadSubmission> Submit(Edge e, TrackType type, RoadFootprints? footprints, Clearing clearing,
            Dictionary<string, (Outcome Outcome, List<string> Reasons)> outcome)
        {
            List<RoadCurveFit.Cubic> fitted = footprints == null ? RoadCurveFit.Fit(e.Line, type.WidthMeters / 2d) : FitClear(e.Line, type.WidthMeters / 2d, footprints, 0, clearing);
            if (fitted.Count == 0) yield break;
            if (footprints != null && e.Twins != null && type.Tracks == 2 && ClearPairedTram(fitted, e.Twins, type.WidthMeters / 2, footprints))
                Note(outcome, e.Feature, Outcome.Approximated, "the double tram track follows the other mapped track beside the freeway to keep clear of the road");
            var curves = new List<RoadsLayer.Curve>(fitted.Count + 1);
            for (int i = 0; i < fitted.Count; i++)
            {
                RoadCurveFit.Cubic s = fitted[i];
                curves.Add(new RoadsLayer.Curve(
                    i == 0 ? e.From : e.Id + ":joint:" + i.ToString(CultureInfo.InvariantCulture),
                    i == fitted.Count - 1 ? e.To : e.Id + ":joint:" + (i + 1).ToString(CultureInfo.InvariantCulture),
                    i == 0 ? e.Line[0] : s.A, s.B, s.C, i == fitted.Count - 1 ? e.Line[e.Line.Count - 1] : s.D));
            }
            if (curves.Count == 1 && curves[0].StartId == curves[0].EndId) curves = curves[0].Halves(e.Id + ":joint:half").ToList();
            foreach (RoadsLayer.Curve c in curves)
                yield return new RoadSubmission(e.Feature, RoadsLayer.SourceId(e.Way), e.Id, type.PrefabId, c.StartId, c.EndId, c.A, c.B, c.C, c.D, e.Way.Semantics.Name);
        }

        // A freeway spread can crowd one side of a mapped pair. Only move fitted joints
        // inside the pair, keeping both ends and tangents. Reject a new road contact anywhere on a changed curve.
        private static bool ClearPairedTram(List<RoadCurveFit.Cubic> curves, List<List<RoadPoint>> twins, double half, RoadFootprints roads)
        {
            var trial = curves.ToList();
            bool moved = false;
            for (int i = 1; i < curves.Count; i++)
            {
                RoadCurveFit.Cubic left = trial[i - 1], right = trial[i];
                RoadPoint p = right.A;
                if (!roads.Contacts(p, half).Any(roads.IsFreeway)) continue;
                foreach (var line in twins)
                {
                    var (k, at, distance) = Project(line, p);
                    if (distance < PairMinMetres || distance > PairMaxMetres) continue;
                    RoadPoint u = Unit(line[k], line[k + 1]), v = Unit(p, right.B);
                    if (Math.Abs(u.X * v.X + u.Z * v.Z) < 0.95) continue;
                    // Keep a small margin inside the pair where a service road flanks the far side.
                    double shift = distance;
                    while (shift >= ClearStepMetres && roads.Contacts(Lerp(p, at, shift / distance), half + 0.25).Any())
                        shift -= ClearStepMetres;
                    if (shift < ClearStepMetres) continue;
                    RoadPoint target = Lerp(p, at, shift / distance);
                    RoadPoint Shift(RoadPoint h) => new RoadPoint(h.X + target.X - p.X, h.Z + target.Z - p.Z);
                    trial[i - 1] = new RoadCurveFit.Cubic(left.A, left.B, Shift(left.C), target);
                    trial[i] = new RoadCurveFit.Cubic(target, Shift(right.B), right.C, right.D);
                    moved = true;
                    break;
                }
            }
            if (!moved) return false;
            for (int i = 0; i < trial.Count; i++)
            {
                var c = trial[i];
                if (Distance(c.A, curves[i].A) == 0 && Distance(c.D, curves[i].D) == 0) continue;
                if (Distance(c.A, c.D) < ClearMinimumPieceMetres || Distance(c.A, c.B) + Distance(c.B, c.C) + Distance(c.C, c.D) > RoadCurveFit.MaximumLengthMetres
                    || RoadCurveFit.MinimumRadius(c.A, c.B, c.C, c.D) < half) return false;
                IEnumerable<RoadSubmission> Contacts(RoadCurveFit.Cubic a) =>
                    Sample(a.A, a.B, a.C, a.D, 1).SelectMany(p => roads.Contacts(p, half)).Distinct();
                var previous = new HashSet<RoadSubmission>(Contacts(curves[i]));
                if (Contacts(c).Any(r => roads.IsFreeway(r) || !previous.Contains(r))) return false;
            }
            curves.Clear();
            curves.AddRange(trial);
            return true;
        }

        // Ticket 181: track ends move at most this far along their track, in steps this long.
        private const double ClearMoveMetres = 10d, ClearStepMetres = 0.5d;
        // A piece shortened by moving an end keeps at least this length.
        private const double ClearMinimumPieceMetres = 12d;

        /// <summary>
        /// Ticket 181: curves fitted to a track with no joint between two curves inside a road. A joint inside one is
        /// moved along the track, at most <see cref="ClearMoveMetres"/>, to the nearest point clear of the roads, and
        /// both sides fitted again. The track's line is not moved; only where one curve ends and the next begins.
        /// </summary>
        private static List<RoadCurveFit.Cubic> FitClear(List<RoadPoint> line, double half, RoadFootprints footprints, int depth, Clearing clearing)
        {
            List<RoadCurveFit.Cubic> fitted = RoadCurveFit.Fit(line, half);
            int left = 0;
            for (int i = 1; i < fitted.Count; i++)
            {
                RoadPoint joint = fitted[i].A;
                if (!footprints.Covers(joint, half)) continue;
                double? split = depth >= 3 ? null : ClearPoint(line, ArcAt(line, joint), half, footprints, ClearMinimumPieceMetres, ClearMinimumPieceMetres);
                if (split == null) { left++; continue; }
                (List<RoadPoint> head, List<RoadPoint> rest) = CutAt(line, split.Value);
                // A joint the fit needs there (a sharp mapped corner) comes back on either side: it stays where it is.
                List<RoadCurveFit.Cubic> plainHead = RoadCurveFit.Fit(head, half), plainRest = RoadCurveFit.Fit(rest, half);
                if (plainHead.Count == 0 || plainRest.Count == 0 || plainHead.Skip(1).Concat(plainRest.Skip(1)).Any(c => Distance(c.A, joint) < 1d)) { left++; continue; }
                clearing.JointsMoved++;
                List<RoadCurveFit.Cubic> result = FitClear(head, half, footprints, depth + 1, clearing);
                List<RoadCurveFit.Cubic> tail = FitClear(rest, half, footprints, depth + 1, clearing);
                // Both sides meet at exactly the cut point.
                RoadPoint at = head[head.Count - 1];
                RoadCurveFit.Cubic h = result[result.Count - 1], t = tail[0];
                result[result.Count - 1] = new RoadCurveFit.Cubic(h.A, h.B, h.C, at);
                tail[0] = new RoadCurveFit.Cubic(at, t.B, t.C, t.D);
                result.AddRange(tail);
                return result;
            }
            clearing.JointsLeft += left;
            return fitted;
        }

        // The nearest distance along a line to s, at most ClearMoveMetres away and inside the line by the keeps, where a track is clear of the roads.
        private static double? ClearPoint(List<RoadPoint> line, double s, double half, RoadFootprints footprints, double keepStart, double keepEnd)
        {
            double total = LengthOf(line);
            for (double d = ClearStepMetres; d <= ClearMoveMetres + 1e-9; d += ClearStepMetres)
                foreach (double at in new[] { s + d, s - d })
                    if (at > keepStart && at < total - keepEnd && !footprints.Covers(PointAt(line, at), half)) return at;
            return null;
        }

        /// <summary>
        /// Ticket 181: where two track pieces of one kind meet at a mapped node inside a road, with no level crossing
        /// mapped there, the place where one ends and the other begins is moved along the track, at most
        /// <see cref="ClearMoveMetres"/>, out of the road. The tracks are not moved; one piece is a little longer and the other shorter.
        /// </summary>
        private static void ClearWayEnds(List<Edge> edges, RoadFootprints footprints, RoadCatalogue catalogue, HashSet<long> crossings, Dictionary<string, int> levels,
            Dictionary<string, (Outcome Outcome, List<string> Reasons)> outcome, Clearing clearing)
        {
            var at = new Dictionary<string, List<Edge>>(StringComparer.Ordinal);
            foreach (Edge e in edges.Where(e => !e.Dropped && !e.OnStreet))
                foreach (string id in new[] { e.From, e.To })
                {
                    if (!at.TryGetValue(id, out List<Edge>? list)) at[id] = list = new List<Edge>();
                    list.Add(e);
                }
            foreach (KeyValuePair<string, List<Edge>> p in at.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                long? node = OsmNode(p.Key);
                if (p.Value.Count != 2 || node == null || crossings.Contains(node.Value)) continue;
                Edge a = p.Value[0], b = p.Value[1];
                if (a == b || a.Kind != b.Kind) continue;
                double half = Math.Max(TrackHalf(catalogue, a), TrackHalf(catalogue, b));
                if (!footprints.Covers(Oriented(a, p.Key)[0], half)) continue;
                if (levels.ContainsKey(RoadsLayer.SourceId(a.Way)) || levels.ContainsKey(RoadsLayer.SourceId(b.Way))) { clearing.EndsLeft++; continue; }
                bool moved = false;
                for (double d = ClearStepMetres; d <= ClearMoveMetres + 1e-9 && !moved; d += ClearStepMetres)
                    foreach ((Edge into, Edge other) in new[] { (b, a), (a, b) })
                    {
                        List<RoadPoint> line = Oriented(into, p.Key);
                        if (LengthOf(line) - d < ClearMinimumPieceMetres || footprints.Covers(PointAt(line, d), half)) continue;
                        (List<RoadPoint> head, List<RoadPoint> rest) = CutAt(line, d);
                        List<RoadPoint> grown = Enumerable.Reverse(head).Concat(Oriented(other, p.Key).Skip(1)).ToList();
                        SetOriented(into, p.Key, rest);
                        SetOriented(other, p.Key, grown);
                        Note(outcome, other.Feature, a.Double != b.Double ? Outcome.Approximated : (Outcome?)null,
                            "where it meets the next track piece inside a road, the two meet up to 10 m along the track, clear of the road" + (a.Double != b.Double ? " (the double track begins or ends there)" : string.Empty));
                        clearing.EndsMoved++;
                        moved = true;
                        break;
                    }
                if (!moved) clearing.EndsLeft++;
            }
        }

        private static double TrackHalf(RoadCatalogue catalogue, Edge e) => (Choose(catalogue, e).Item1?.WidthMeters ?? 8d) / 2d;

        // "rail:osm:node:N:family:..." gives N.
        private static long? OsmNode(string id)
        {
            const string prefix = "rail:osm:node:";
            if (!id.StartsWith(prefix, StringComparison.Ordinal)) return null;
            int end = id.IndexOf(':', prefix.Length);
            return long.TryParse(end < 0 ? id.Substring(prefix.Length) : id.Substring(prefix.Length, end - prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : (long?)null;
        }

        // Nodes where a track may meet a road on purpose: mapped crossings, and nodes shared with a way that is not railway.
        private static HashSet<long> BufferStops(TransportDataset dataset) =>
            new HashSet<long>(dataset.Nodes.Where(n => n.Tags.Any(t => t.Key == "railway" && t.Value == "buffer_stop")).Select(n => n.OsmNodeId));

        private static HashSet<long> CrossingNodes(TransportDataset dataset)
        {
            var nodes = new HashSet<long>(dataset.Ways.Where(w => w.Semantics.Railway.Length == 0).SelectMany(w => w.OrderedNodeIds));
            foreach (TransportNode n in dataset.Nodes)
                if (n.Tags.Any(t => t.Key == "railway" && (t.Value == "level_crossing" || t.Value == "crossing" || t.Value == "tram_level_crossing" || t.Value == "tram_crossing"))) nodes.Add(n.OsmNodeId);
            return nodes;
        }

        // An edge's line starting at the end with this id.
        private static List<RoadPoint> Oriented(Edge e, string id)
        {
            var line = new List<RoadPoint>(e.Line);
            if (e.From != id) line.Reverse();
            return line;
        }

        private static void SetOriented(Edge e, string id, List<RoadPoint> line)
        {
            var copy = new List<RoadPoint>(line);
            if (e.From != id) copy.Reverse();
            e.Line.Clear();
            e.Line.AddRange(copy);
        }

        private static double LengthOf(IReadOnlyList<RoadPoint> line)
        {
            double length = 0;
            for (int i = 0; i + 1 < line.Count; i++) length += Distance(line[i], line[i + 1]);
            return length;
        }

        // The distance along a line to its nearest point to p.
        private static double ArcAt(IReadOnlyList<RoadPoint> line, RoadPoint p)
        {
            (int seg, RoadPoint at, _) = Project(line, p);
            double s = 0;
            for (int i = 0; i < seg; i++) s += Distance(line[i], line[i + 1]);
            return s + Distance(line[seg], at);
        }

        private static RoadPoint PointAt(IReadOnlyList<RoadPoint> line, double s)
        {
            double run = 0;
            for (int i = 0; i + 1 < line.Count; i++)
            {
                double len = Distance(line[i], line[i + 1]);
                if (run + len >= s) return Lerp(line[i], line[i + 1], len < 1e-9 ? 0 : (s - run) / len);
                run += len;
            }
            return line[line.Count - 1];
        }

        // A line cut at a distance along it: the part before (ending at the cut) and after (starting at it).
        private static (List<RoadPoint> Head, List<RoadPoint> After) CutAt(IReadOnlyList<RoadPoint> line, double s)
        {
            RoadPoint q = PointAt(line, s);
            var head = new List<RoadPoint>();
            var rest = new List<RoadPoint> { q };
            double run = 0;
            for (int i = 0; i < line.Count; i++)
            {
                if (i > 0) run += Distance(line[i - 1], line[i]);
                if (run < s) { if (run < s - 0.05) head.Add(line[i]); }
                else if (run > s + 0.05) rest.Add(line[i]);
            }
            if (head.Count == 0) head.Add(line[0]);
            head.Add(q);
            return (head, rest);
        }

        /// <summary>
        /// Final plan's track ends no other piece shares, by what the mapped railway does there (ticket 181).
        /// </summary>
        private static TrackEndCounts CountTrackEnds(RoadsPlan plan, TransportDataset dataset, double mapSizeMetres, out HashSet<string> shouldJoin)
        {
            shouldJoin = new HashSet<string>(StringComparer.Ordinal);
            var uses = new Dictionary<string, (int Count, RoadPoint At, string Source)>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions)
                foreach ((string id, RoadPoint p) in new[] { (s.StartEndpoint, s.Start), (s.EndEndpoint, s.End) })
                    uses[id] = uses.TryGetValue(id, out var u) ? (u.Count + 1, u.At, u.Source) : (1, p, s.SourceId);
            var built = new HashSet<string>(plan.Submissions.Select(s => s.SourceId), StringComparer.Ordinal);
            var bufferStops = BufferStops(dataset);
            var railwayAt = new Dictionary<long, List<TransportWay>>();
            foreach (TransportWay w in dataset.Ways.Where(w => w.Semantics.Railway.Length != 0))
                foreach (long n in w.OrderedNodeIds.Distinct())
                {
                    if (!railwayAt.TryGetValue(n, out List<TransportWay>? list)) railwayAt[n] = list = new List<TransportWay>();
                    list.Add(w);
                }
            int stops = 0, lineEnds = 0, edge = 0, unbuilt = 0, builtOn = 0;
            double border = mapSizeMetres > 0 ? mapSizeMetres / 2 - 25d : double.PositiveInfinity;
            foreach (KeyValuePair<string, (int Count, RoadPoint At, string Source)> u in uses)
            {
                if (u.Value.Count != 1 || u.Key.StartsWith("rail:street:", StringComparison.Ordinal)) continue;
                long? node = OsmNode(u.Key);
                if (Math.Max(Math.Abs(u.Value.At.X), Math.Abs(u.Value.At.Z)) >= border) edge++;
                else if (node != null && bufferStops.Contains(node.Value)) stops++;
                else if (node == null || !railwayAt.TryGetValue(node.Value, out List<TransportWay>? ways)) { builtOn++; shouldJoin.Add(u.Key); }
                else if (ways.Count == 1 && (ways[0].OrderedNodeIds[0] == node.Value || ways[0].OrderedNodeIds[ways[0].OrderedNodeIds.Count - 1] == node.Value)) lineEnds++;
                else if (ways.Any(w => RoadsLayer.SourceId(w) != u.Value.Source && built.Contains(RoadsLayer.SourceId(w)))
                    || ways.Any(w => RoadsLayer.SourceId(w) == u.Value.Source && w.OrderedNodeIds[0] != node.Value && w.OrderedNodeIds[w.OrderedNodeIds.Count - 1] != node.Value)) { builtOn++; shouldJoin.Add(u.Key); }
                else unbuilt++;
            }
            return new TrackEndCounts(stops, lineEnds, edge, unbuilt, builtOn);
        }

        /// <summary>Ticket 181: how many track piece ends were moved out of a road, for the report.</summary>
        private sealed class Clearing
        {
            public int JointsMoved { get; set; }
            public int JointsLeft { get; set; }
            public int EndsMoved { get; set; }
            public int EndsLeft { get; set; }

            public string? Note()
            {
                if (JointsMoved + JointsLeft + EndsMoved + EndsLeft == 0) return null;
                return "Track piece ends inside a road, where the game would join the track to the road: " + N(JointsMoved + EndsMoved) + " moved along their track (at most "
                    + N((int)ClearMoveMetres) + " m) clear of it, " + N(JointsLeft + EndsLeft) + " left there with no clear place that near";
            }

            private static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Ticket 181: where the planned ground roads lie, each as wide as its road type, so track ends can be kept out of them.
        /// </summary>
        private sealed class RoadFootprints
        {
            // Beyond the road's and the track's half widths: the game's junction corners and curbs reach a little farther.
            private const double MarginMetres = 1.5d;
            private readonly Dictionary<(long, long), List<(RoadPoint A, RoadPoint B, double Half, RoadSubmission Road)>> _cells =
                new Dictionary<(long, long), List<(RoadPoint, RoadPoint, double, RoadSubmission)>>();
            private readonly HashSet<string> _freeways;
            public bool IsFreeway(RoadSubmission s) => _freeways.Contains(s.PrefabId);
            private readonly double _widest;

            public RoadFootprints(RoadsPlan roads, RoadCatalogue catalogue)
            {
                _freeways = new HashSet<string>(catalogue.Types.Where(t => t.Highway).Select(t => t.PrefabId), StringComparer.Ordinal);
                var widths = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (RoadType t in catalogue.Types) if (!widths.ContainsKey(t.PrefabId)) widths[t.PrefabId] = t.WidthMeters;
                foreach (RoadSubmission s in roads.Submissions)
                {
                    if (s.Level != 0) continue;
                    double half = (widths.TryGetValue(s.PrefabId, out double w) ? w : 8d) / 2d;
                    _widest = Math.Max(_widest, half);
                    List<RoadPoint> line = Sample(s.Start, s.Control1, s.Control2, s.End);
                    for (int i = 0; i + 1 < line.Count; i++)
                        foreach ((long, long) cell in Cells(line[i], line[i + 1], 0))
                        {
                            if (!_cells.TryGetValue(cell, out var list)) _cells[cell] = list = new List<(RoadPoint, RoadPoint, double, RoadSubmission)>();
                            list.Add((line[i], line[i + 1], half, s));
                        }
                }
            }

            /// <summary>A track this wide (half) with its end here would touch a road.</summary>
            public bool Covers(RoadPoint p, double trackHalf) => Contacts(p, trackHalf + MarginMetres).Any();

            public IEnumerable<RoadSubmission> Contacts(RoadPoint p, double trackHalf)
            {
                double reach = _widest + trackHalf;
                foreach ((long, long) cell in Cells(p, p, reach))
                    if (_cells.TryGetValue(cell, out var list))
                        foreach (var (a, b, half, road) in list)
                            if (DistanceToSegment(p, a, b) < half + trackHalf) yield return road;
            }
        }

        // Roads and tracks as one catalogue for the grade separation and the finish: a track is a
        // road type of its width; train tracks climb as gently as motorways.
        private static RoadCatalogue Joint(RoadCatalogue catalogue) =>
            new RoadCatalogue(catalogue.GameVersion, catalogue.Types.Concat(catalogue.Tracks.Select(t =>
                new RoadType(t.PrefabId, t.WidthMeters, 1, t.OneWay ? 0 : 1, t.OneWay, t.Kind == TrackKind.Train, t.BuildsOnGround, t.UpgradeOnly, 0, 0, 0, 0,
                    t.MinimumEdgeLengthMeters, t.Height, null))), catalogue.ProvisionalNote, catalogue.Tracks);

        private static void Note(Dictionary<string, (Outcome Outcome, List<string> Reasons)> outcome, string feature, Outcome? to, string reason)
        {
            if (!outcome.TryGetValue(feature, out var o)) o = (Outcome.Built, new List<string>());
            if (o.Outcome == Outcome.Skipped && to != Outcome.Skipped) return;
            if (to == Outcome.Skipped && o.Outcome != Outcome.Skipped) o.Reasons.Clear();
            o.Reasons.Add(reason);
            outcome[feature] = (to == null ? o.Outcome : to == Outcome.Skipped || o.Outcome == Outcome.Built ? to.Value : o.Outcome, o.Reasons);
        }

        internal static string FeatureName(TransportWay way)
        {
            string name = way.Semantics.Name.Length != 0 ? way.Semantics.Name : way.Semantics.Reference;
            return "railway " + RoadsLayer.SourceId(way) + (name.Length != 0 ? " " + name : string.Empty) + " (" + way.Semantics.Railway + ")";
        }

        private static string Tag(TransportWay way, string key) =>
            way.Tags.FirstOrDefault(t => t.Key == key)?.Value?.ToLowerInvariant() ?? string.Empty;

        private static string Percent(double share) => Math.Round(100 * share).ToString(CultureInfo.InvariantCulture) + " %";

        private static RoadPoint Cs2(MapCoordinateContext context, LocalCoordinate local)
        {
            Cs2HorizontalCoordinate p = context.LocalToCS2(local);
            return new RoadPoint(p.X, p.Z);
        }

        private static List<RoadPoint> Sample(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d, double step = Step)
        {
            double length = Distance(a, b) + Distance(b, c) + Distance(c, d);
            int n = Math.Max(1, (int)Math.Ceiling(length / step));
            var points = new List<RoadPoint>(n + 1);
            for (int i = 0; i <= n; i++)
            {
                double t = i / (double)n, u = 1 - t;
                points.Add(new RoadPoint(u * u * u * a.X + 3 * u * u * t * b.X + 3 * u * t * t * c.X + t * t * t * d.X,
                    u * u * u * a.Z + 3 * u * u * t * b.Z + 3 * u * t * t * c.Z + t * t * t * d.Z));
            }
            return points;
        }

        // Points every Step metres along a line, with the line's direction there.
        private static List<(RoadPoint, RoadPoint)> Samples(IReadOnlyList<RoadPoint> line)
        {
            var result = new List<(RoadPoint, RoadPoint)>();
            double carry = Step / 2d;
            for (int i = 0; i + 1 < line.Count; i++)
            {
                RoadPoint a = line[i], b = line[i + 1];
                double len = Distance(a, b);
                if (len < 1e-6) continue;
                RoadPoint dir = Unit(a, b);
                double at = carry;
                for (; at < len; at += Step) result.Add((new RoadPoint(a.X + dir.X * at, a.Z + dir.Z * at), dir));
                carry = at - len;
            }
            return result;
        }

        private static IEnumerable<(long, long)> Cells(RoadPoint a, RoadPoint b, double margin)
        {
            long x0 = (long)Math.Floor((Math.Min(a.X, b.X) - margin) / CellMetres), x1 = (long)Math.Floor((Math.Max(a.X, b.X) + margin) / CellMetres);
            long z0 = (long)Math.Floor((Math.Min(a.Z, b.Z) - margin) / CellMetres), z1 = (long)Math.Floor((Math.Max(a.Z, b.Z) + margin) / CellMetres);
            for (long x = x0; x <= x1; x++)
                for (long z = z0; z <= z1; z++)
                    yield return (x, z);
        }

        private static (long, long) Cell(RoadPoint p) => ((long)Math.Floor(p.X / CellMetres), (long)Math.Floor(p.Z / CellMetres));

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static RoadPoint Unit(RoadPoint a, RoadPoint b)
        {
            double len = Math.Max(1e-9, Distance(a, b));
            return new RoadPoint((b.X - a.X) / len, (b.Z - a.Z) / len);
        }

        private static RoadPoint Lerp(RoadPoint a, RoadPoint b, double t) => new RoadPoint(a.X + (b.X - a.X) * t, a.Z + (b.Z - a.Z) * t);

        // The nearest point of a line to p: its segment, the point and the distance.
        private static (int Segment, RoadPoint At, double D) Project(IReadOnlyList<RoadPoint> line, RoadPoint p)
        {
            (int, RoadPoint, double) best = (0, line[0], double.MaxValue);
            for (int i = 0; i + 1 < line.Count; i++)
            {
                RoadPoint a = line[i], b = line[i + 1];
                double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
                double t = l2 < 1e-12 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
                var q = new RoadPoint(a.X + t * dx, a.Z + t * dz);
                double d = Distance(p, q);
                if (d < best.Item3) best = (i, q, d);
            }
            return best;
        }

        private static double DistanceToSegment(RoadPoint p, RoadPoint a, RoadPoint b)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
            double t = l2 < 1e-12 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
            return Distance(p, new RoadPoint(a.X + t * dx, a.Z + t * dz));
        }

        private sealed class Edge
        {
            public Edge(Kind kind, TransportWay way, string feature, string id, string from, string to, List<RoadPoint> line, bool oneWay, bool mapped)
            {
                Kind = kind; Way = way; Feature = feature; Id = id; From = from; To = to; Line = line; OneWay = oneWay; Mapped = mapped;
            }
            /// <summary>The track's direction is mapped (oneway or railway:preferred_direction), one way or both.</summary>
            public bool Mapped { get; }
            public Kind Kind { get; }
            public TransportWay Way { get; }
            public string Feature { get; }
            public string Id { get; }
            public string From { get; set; }
            public string To { get; set; }
            public List<RoadPoint> Line { get; }
            public bool OneWay { get; }
            public double Length
            {
                get
                {
                    double length = 0;
                    for (int i = 0; i + 1 < Line.Count; i++) length += Distance(Line[i], Line[i + 1]);
                    return length;
                }
            }
            public List<List<RoadPoint>>? Twins { get; set; }
            public bool Double { get; set; }
            public bool Dropped { get; set; }
            public bool OnStreet { get; set; }
            public List<RoadSubmission> Streets { get; set; } = new List<RoadSubmission>();
        }
    }
}
