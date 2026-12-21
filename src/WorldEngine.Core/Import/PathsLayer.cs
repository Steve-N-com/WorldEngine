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
    /// Plans the Paths Layer after the roads: footpaths, cycle paths, shared paths, pedestrian
    /// streets and steps from the same OpenStreetMap download, split where they meet each other and
    /// the roads, one curve fit per piece, a vanilla path type chosen by what its lanes carry. A path
    /// end on a road takes the road's endpoint (or an attachment on the road piece), so paths and
    /// roads share nodes. Sidewalks and crossings drawn as their own lines are left out and counted.
    /// </summary>
    /// <remarks>
    /// Detail levels: Main roads plans only cycle and shared paths on international, national and
    /// regional cycle routes; Streets adds every other cycle and shared path, pedestrian streets and
    /// footpaths and steps that have a name, are on a walking route or link streets; Everything plans
    /// every path, private ones included.
    /// <para>Types: what pedestrians use is a footpath (Pavement Path, the wide one for pedestrian
    /// streets); a cycleway walkers may use (tagged, or by the country's default) and a path designated
    /// for bikes carry both; bike-only paths only where walking is not allowed or a footway is mapped
    /// beside them. A path beside a road with sidewalks is the road's own sidewalk and is left out.</para>
    /// </remarks>
    /// <summary>The Paths Layer's grade-separation limits (path bridges and tunnels, ticket #81).</summary>
    public static class PathGradeSeparation
    {
        /// <inheritdoc cref="PathsLayer.PathGrade"/>
        public const double Grade = PathsLayer.PathGrade;
        /// <inheritdoc cref="PathsLayer.TunnelDepthMetres"/>
        public const double TunnelDepthMetres = PathsLayer.TunnelDepthMetres;
        /// <inheritdoc cref="PathsLayer.WaterClearanceMetres"/>
        public const double WaterClearanceMetres = PathsLayer.WaterClearanceMetres;
        /// <inheritdoc cref="PathsLayer.ElevatedMetres"/>
        public const double ElevatedMetres = PathsLayer.ElevatedMetres;
    }

    internal static class PathsLayer
    {
        private const string Feature = "Paths";

        /// <summary>A path end on a road's node this close to the road's curve joins the road.</summary>
        private const double JoinMetres = 4d;

        /// <summary>A dead end this far beyond a road's outline still joins the road (drawn up to the kerb).</summary>
        private const double KerbMetres = 1d;

        /// <summary>Spacing of the samples that look for roads and water along a path piece.</summary>
        private const double SampleMetres = 2d;

        /// <summary>Path nodes this close to a raised or lowered path along the paths are not joined to a road they reach (ticket #92): its ramps may need them.</summary>
        private const double RampReachMetres = 120d;

        /// <summary>A path piece with this share of its samples inside a road's outline runs along the road: the road's own sidewalk.</summary>
        private const double InsideRoadShare = 0.5d;

        /// <summary>The narrowest path type's half width, for joins planned before the type of every path at a node is known.</summary>
        private const double PathHalfWidthMetres = 2d;

        private const double LengthBufferMetres = 0.16d;

        /// <summary>The width asked of the path types for a pedestrian street: the game's wide footpath.</summary>
        private const double WidePathMetres = 8d;

        /// <summary>A path running along a road with sidewalks, its centre line this far from the road's edge or nearer, is the road's own sidewalk (or kerb-side cycle track).</summary>
        private const double SidewalkGapMetres = 8d;

        /// <summary>Directions within this angle count as running along a road.</summary>
        private const double AlongDegrees = 25d;

        /// <summary>Beyond a collapsed roundabout's ring and its road's half width, the game's ring and its sidewalks fill this much more.</summary>
        private const double RoundaboutMarginMetres = 6d;

        private static readonly HashSet<string> PathHighways = new HashSet<string>(StringComparer.Ordinal) { "footway", "path", "cycleway", "pedestrian", "steps", "bridleway", "corridor", "sidewalk", "crossing" };
        private static readonly HashSet<string> GradeTags = new HashSet<string>(StringComparer.Ordinal) { "bridge", "tunnel", "layer", "level", "covered", "location" };
        private static readonly HashSet<string> MainCycleNetworks = new HashSet<string>(StringComparer.Ordinal) { "icn", "ncn", "rcn" };
        private static readonly HashSet<string> WalkingRoutes = new HashSet<string>(StringComparer.Ordinal) { "foot", "hiking", "walking", "bicycle", "mtb" };

        /// <summary>What a mapped path is planned as.</summary>
        internal enum PathClass { Cycle, Shared, PedestrianStreet, Foot, Steps }

        public static async Task<PathsPlan?> PlanAsync(ImportRequest request, MapCoordinateContext context, ISourceData source, IProgress<string>? progress,
            List<ReportEntry> report, List<string> notes, CancellationToken token, RoadsPlan? roads, WaterPlan? water, TerrainPlan? terrain, RailPlan? rail = null, string overpassFailed = "")
        {
            RoadCatalogue? catalogue = request.RoadCatalogue;
            if (catalogue == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "the game's road and path catalogue was not available, so no path type could be chosen"));
                return null;
            }
            if (catalogue.Paths.Count == 0)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "the game's catalogue lists no walking or cycling path types" + (catalogue.PathsProvisionalNote.Length > 0 ? " (" + catalogue.PathsProvisionalNote + ")" : string.Empty)));
                return null;
            }

            // The roads' download has every highway way; roads from map tiles bring the tiles' path ways
            // (ticket #86); without either (Roads unchecked) download it here.
            TransportDataset? dataset = roads?.SourceDataset ?? roads?.TilesDataset;
            bool fromTiles = roads?.SourceDataset == null && roads?.TilesDataset != null;
            if (dataset == null)
            {
                // The roads already waited out the road servers' budget: no second wait for the same servers.
                if (overpassFailed.Length > 0)
                {
                    report.Add(new ReportEntry(Outcome.Skipped, Feature, "the paths need the OpenStreetMap download, which failed for the roads: " + overpassFailed));
                    return null;
                }
                try { dataset = (await RoadsLayer.DownloadAsync(context, source, progress, token, Providers.Networking.DownloadBudget.ForBusyServers(request.RoadDownloadBudget, request.RoadRetryPause)).ConfigureAwait(false)).Dataset; }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    report.Add(new ReportEntry(Outcome.Skipped, Feature, "the OpenStreetMap path download failed: " + ex.Message));
                    return null;
                }
            }
            token.ThrowIfCancellationRequested();
            int firstEntry = report.Count;
            var step = PlanTiming.Time(Feature, "choosing paths");
            progress?.Report("Paths: choosing paths");
            notes.Add("Detail level " + RoadSelection.DisplayName(request.DetailLevel) + ": " + LevelNote(request.DetailLevel));
            if (roads != null && roads.CycleLanes.Roads > 0 && roads.CycleLanes.WithBikeLanes < roads.CycleLanes.Roads)
                notes.Add((roads.CycleLanes.Roads - roads.CycleLanes.WithBikeLanes).ToString(CultureInfo.InvariantCulture)
                    + " roads with a painted cycle lane or cycle track were given a road type without bike lanes: the game has none that fits (bike lanes are a road upgrade there); the lanes are not built as paths");

            // Who may use an untagged cycleway: the country's default (OSM wiki, access restrictions).
            (bool? footOnCycleway, string region) = PathAccessDefaults.At(request.Centre.LatitudeDegrees, request.Centre.LongitudeDegrees);
            notes.Add("Cycleways without a foot tag: " + (footOnCycleway == false
                ? "pedestrians are not allowed by default in " + region + ", so they are built as cycle paths"
                : "pedestrians are allowed " + (footOnCycleway == true ? "by default in " + region : "unless tagged otherwise (no country default known here)") + ", so they are built as paths for walking and cycling"));

            IReadOnlyList<RoadSubmission> streetSubs = roads?.Submissions ?? Array.Empty<RoadSubmission>();
            var streetWayIds = new HashSet<long>(WayIds(streetSubs));
            var leftOut = new Dictionary<string, (int Count, string Reason)>(StringComparer.Ordinal);
            void LeaveOut(string summary, string reason) => leftOut[summary] = (leftOut.TryGetValue(summary, out var n) ? n.Count + 1 : 1, reason);
            List<(TransportWay Way, PathClass Class)> levelled = SelectMappedPaths(dataset, request.DetailLevel, streetWayIds, footOnCycleway, LeaveOut);

            // One graph with the roads' own ways and the ground-level tracks' ways, so paths are split
            // where they meet a road or cross a track at grade (they share the node, as a road does at a
            // level crossing). Tracks on bridges or in tunnels are left alone: a path passes under or over them.
            RoadSubmission[] trackSubs = rail?.Tracks.Submissions.Where(s => s.Level == 0).ToArray() ?? Array.Empty<RoadSubmission>();
            var roadSubs = streetSubs.Concat(trackSubs).ToArray();
            int streetCount = streetSubs.Count;
            var trackFeatures = new HashSet<string>(trackSubs.Select(s => s.Feature), StringComparer.Ordinal);
            var roadWayIds = new HashSet<long>(WayIds(roadSubs));
            TransportWay[] roadWays = dataset.Ways.Where(w => roadWayIds.Contains(w.OsmWayId)).ToArray();
            // A way mapped as a path and as a railway or road at once is built as that railway or road only (Volos: a heritage
            // railway also tagged as a footway stopped every path of the map).
            foreach (var (way, _) in levelled.Where(p => roadWayIds.Contains(p.Way.OsmWayId)))
                report.Add(new ReportEntry(Outcome.Skipped, FeatureName(way), "it is also mapped as a railway or road, which is built in its place"));
            levelled = levelled.Where(p => !roadWayIds.Contains(p.Way.OsmWayId)).ToList();
            var roadNodes = new HashSet<long>(roadWays.SelectMany(w => w.OrderedNodeIds));
            Dictionary<long, (TransportWay Way, PathClass Class)> pathWays = levelled.GroupBy(p => p.Way.OsmWayId).ToDictionary(g => g.Key, g => g.First());

            step.Dispose();
            step = PlanTiming.Time(Feature, "junctions");
            progress?.Report("Paths: splitting paths where they meet");
            CanonicalTransportGraph graph;
            long[] collapsed;
            try
            {
                graph = new TransportTopologyCompiler().Compile(AtGroundLevel(dataset, levelled.Select(p => p.Way).Concat(roadWays).ToList(), out collapsed), context);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "the path network could not be prepared: " + ex.Message));
                return null;
            }
            token.ThrowIfCancellationRequested();

            var types = new Dictionary<long, (string PrefabId, double Width, double MinEdge, bool OneWay, string Approximation)>();
            int outside = 0;
            var readable = new HashSet<long>();
            foreach (long id in collapsed)
                if (pathWays.TryGetValue(id, out var p)) report.Add(new ReportEntry(Outcome.Skipped, FeatureName(p.Way), "all of its points lie at one position"));
            foreach (TransportGraphWayOutcome outcome in graph.Report.WayOutcomes.OrderBy(o => o.SourceWayId))
            {
                if (!pathWays.TryGetValue(outcome.SourceWayId, out var p)) continue;
                if (outcome.Outcome == TransportGraphCompilationOutcomeKind.OutsideAreaOfInterest) { outside++; continue; }
                if (outcome.Outcome != TransportGraphCompilationOutcomeKind.Represented)
                {
                    report.Add(new ReportEntry(Outcome.Skipped, FeatureName(p.Way), "the path could not be read: " + outcome.Reason));
                    continue;
                }
                var type = TypeOf(catalogue, p.Way, p.Class);
                if (type == null)
                {
                    report.Add(new ReportEntry(Outcome.Skipped, FeatureName(p.Way), "no path type in the game fits a " + p.Way.Semantics.Highway + " path"));
                    continue;
                }
                types[p.Way.OsmWayId] = type.Value;
                readable.Add(p.Way.OsmWayId);
            }

            // Endpoints the roads have, by id, with their exact positions.
            var roadEnds = new Dictionary<string, RoadPoint>(StringComparer.Ordinal);
            foreach (RoadSubmission s in roadSubs) { roadEnds[s.StartEndpoint] = s.Start; roadEnds[s.EndEndpoint] = s.End; }
            var widths = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().WidthMeters, StringComparer.Ordinal);
            foreach (TrackType t in catalogue.Tracks) if (!widths.ContainsKey(t.PrefabId)) widths.Add(t.PrefabId, t.WidthMeters);
            var index = new RoadIndex(roadSubs, s => (widths.TryGetValue(s.PrefabId, out double w) ? w : Trees.NetworkCorridors.UnknownWidthMetres) / 2d,
                roads?.BeforeSpread);
            // Streets whose road type has sidewalks of its own: the game's street roads and alleys (narrow ones), not motorways, gravel roads or quays.
            var sidewalkTypes = new HashSet<string>(catalogue.Types.Where(t => t.IsRoadBuilder ? t.Sidewalks == 2
                : !t.Highway && (RoadTypeFamilies.Of(t) == RoadTypeFamily.Street || RoadTypeFamilies.Of(t) == RoadTypeFamily.Alley))
                .Select(t => t.PrefabId), StringComparer.Ordinal);
            bool[] withSidewalks = roadSubs.Select((s, i) => i < streetCount && sidewalkTypes.Contains(s.PrefabId)).ToArray();
            // The collapsed roundabouts: the game builds the ring (and its sidewalks) round the centre junction.
            var zones = (roads?.RoundaboutSources ?? Array.Empty<RoundaboutSource>())
                .Where(r => r.Handling == RoundaboutHandling.Collapsed && r.RadiusMetres > 0)
                .Select(r => new Zone(r.Centre, r.RadiusMetres + r.WidestRoadMetres / 2d + RoundaboutMarginMetres, r.Names.Count > 0 ? r.Names[0] : r.SourceId))
                .ToArray();

            step.Dispose();
            step = PlanTiming.Time(Feature, "joining paths to the roads");
            progress?.Report("Paths: joining paths to the roads");
            TransportGraphEdge[] edges = graph.Edges.Where(e => readable.Contains(e.SourceWayId) && e.Shape.Count >= 2).ToArray();
            var degree = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (TransportGraphEdge e in edges) { degree[e.FromNodeId] = (degree.TryGetValue(e.FromNodeId, out int a) ? a : 0) + 1; degree[e.ToNodeId] = (degree.TryGetValue(e.ToNodeId, out int b) ? b : 0) + 1; }

            // Grade separation: paths in tunnels or below ground are lowered; path bridges crossing a
            // planned road, a ground-level track or water are raised. A bridge over nothing stays on the ground.
            var surfaced = new Dictionary<long, string>();
            Dictionary<long, int> levels = GradeLevels(pathWays.Values.Select(p => p.Way), edges, context, index, water, surfaced);
            // A node only graded paths meet joins a road at a shared node only, never by distance: a
            // footbridge's end above a road's outline is not on the road.
            var ungradedAt = new HashSet<string>(StringComparer.Ordinal);
            foreach (TransportGraphEdge e in edges) if (!levels.ContainsKey(e.SourceWayId)) { ungradedAt.Add(e.FromNodeId); ungradedAt.Add(e.ToNodeId); }

            var ends = new Dictionary<string, End>(StringComparer.Ordinal);
            var attachments = new List<PathAttachment>();
            End EndOf(string nodeId)
            {
                if (ends.TryGetValue(nodeId, out End? known)) return known;
                TransportGraphNode node = graph.GetNode(nodeId);
                return ends[nodeId] = Resolve(node, Cs2(context, node.Coordinate), degree[nodeId] == 1, roadEnds, roadNodes, index, streetCount, attachments, zones, !ungradedAt.Contains(nodeId));
            }

            var notesByWay = new Dictionary<long, List<string>>();
            void Note(long way, string note) { if (!notesByWay.TryGetValue(way, out List<string>? l)) notesByWay[way] = l = new List<string>(); if (!l.Contains(note)) l.Add(note); }
            foreach (KeyValuePair<long, string> s in surfaced) Note(s.Key, s.Value);
            var pieces = new List<(RoadSubmission Piece, long Way, PathClass Class)>();
            foreach (TransportGraphEdge edge in edges.OrderBy(e => (int)pathWays[e.SourceWayId].Class).ThenBy(e => e.SourceWayId).ThenBy(e => e.StableId, StringComparer.Ordinal))
            {
                (TransportWay way, PathClass cls) = pathWays[edge.SourceWayId];
                var type = types[way.OsmWayId];
                End from = EndOf(edge.FromNodeId), to = EndOf(edge.ToNodeId);
                foreach (End end in new[] { from, to })
                    if (end.Moved > 1d) Note(way.OsmWayId, "an end was moved " + end.Moved.ToString("0", CultureInfo.InvariantCulture) + " m onto " + end.RoadFeature);
                if (from.Id == to.Id && edge.FromNodeId != edge.ToNodeId) { Note(way.OsmWayId, "a piece between two joins on the same road point was left out"); continue; }
                int ringEnd = new[] { (End: from, Node: edge.FromNodeId), (End: to, Node: edge.ToNodeId) }
                    .Where(e => e.End.Id == graph.GetNode(e.Node).StableId).Select(e => ZoneOf(zones, e.End.At)).DefaultIfEmpty(-1).Max();
                if (ringEnd >= 0) { Note(way.OsmWayId, "LEFT:would end on the ring of the roundabout at " + zones[ringEnd].Name + ", which the game rebuilds round one junction"); continue; }
                var line = edge.Shape.Select(p => Cs2(context, p.Coordinate)).ToList();
                line[0] = from.At; line[line.Count - 1] = to.At;
                List<RoadCurveFit.Cubic> fitted = RoadCurveFit.Fit(line, type.Width / 2d);
                if (fitted.Count == 0) continue;
                var curves = new List<(string S, string E, RoadPoint A, RoadPoint B, RoadPoint C, RoadPoint D)>();
                for (int i = 0; i < fitted.Count; i++)
                {
                    RoadCurveFit.Cubic c = fitted[i];
                    curves.Add((i == 0 ? from.Id : edge.StableId + ":joint:" + i.ToString(CultureInfo.InvariantCulture),
                        i == fitted.Count - 1 ? to.Id : edge.StableId + ":joint:" + (i + 1).ToString(CultureInfo.InvariantCulture),
                        i == 0 ? from.At : c.A, c.B, c.C, i == fitted.Count - 1 ? to.At : c.D));
                }
                if (curves.Count == 1 && curves[0].S == curves[0].E) curves = Halves(curves[0], edge.StableId + ":joint:half");
                if (type.OneWay && edge.Oneway == TransportOnewayDirection.Reverse)
                    curves = curves.Select(c => (c.E, c.S, c.D, c.C, c.B, c.A)).Reverse().ToList();
                string name = RoadNamesReport.StreetName(way.Semantics.Name, way.Semantics.Reference);
                foreach (var c in curves)
                    pieces.Add((new RoadSubmission(FeatureName(way), RoadsLayer.SourceId(way), edge.StableId, type.PrefabId, c.S, c.E, c.A, c.B, c.C, c.D, name), way.OsmWayId, cls));
            }

            step.Dispose();
            step = PlanTiming.Time(Feature, "sidewalks drawn as paths");
            // Pieces along a road (its own sidewalk drawn as a path) and path bridges over water or a road.
            var joinedIds = new HashSet<string>(roadEnds.Keys, StringComparer.Ordinal);
            foreach (PathAttachment a in attachments) joinedIds.Add(a.Endpoint);
            var kept = new List<(RoadSubmission Piece, long Way, PathClass Class)>();
            foreach (var p in pieces)
            {
                TransportWay way = pathWays[p.Way].Way;
                double half = types[p.Way].Width / 2d;
                // Lowered paths pass under the roads: none of the ground checks apply.
                if (levels.TryGetValue(p.Way, out int level) && level < 0) { kept.Add(p); continue; }
                Sampled s = Along(p.Piece, half, index, withSidewalks, zones, water, joinedIds);
                // A raised path crossing a road is not its sidewalk; one running along a road bridge is.
                if (level > 0 && !(s.Samples > 0 && (s.Inside >= InsideRoadShare * s.Samples || s.Alongside >= InsideRoadShare * s.Samples))) { kept.Add(p); continue; }
                if (s.OnRingRoad > 0 || s.All > 0 && s.Ring >= InsideRoadShare * s.All)
                {
                    Note(p.Way, "LEFT:runs round the roundabout at " + s.Roundabout + ", which the game builds with its own ring and sidewalks");
                    continue;
                }
                if (s.Samples > 0 && s.Inside >= InsideRoadShare * s.Samples)
                {
                    Note(p.Way, "LEFT:" + "runs inside the width of " + s.Road + (trackFeatures.Contains(s.Road) ? " (it would overlap the track)" : " (the road's own sidewalk)"));
                    continue;
                }
                if (s.Samples > 0 && s.Alongside >= InsideRoadShare * s.Samples)
                {
                    Note(p.Way, "LEFT:" + "runs beside " + s.AlongsideRoad + " within " + SidewalkGapMetres.ToString("0", CultureInfo.InvariantCulture) + " m of its edge: "
                        + (p.Class == PathClass.Cycle ? "a kerb-side cycle track, left for the road itself (bike lanes are a road upgrade in the game)"
                            : p.Class == PathClass.Shared ? "the road's own sidewalk (its cycle lane is left for the road itself, a road upgrade in the game)"
                            : "the road's own sidewalk"));
                    continue;
                }
                // Ticket #92: a path whose outline lies on a road's for half its length is the road's
                // sidewalk drawn close in; the game flagged 28-35% of the pieces touching a road's outline.
                if (level == 0 && s.Samples > 0 && s.Overlap >= InsideRoadShare * s.Samples)
                {
                    Note(p.Way, "LEFT:runs on the outline of " + s.OverlapRoad + (trackFeatures.Contains(s.OverlapRoad) ? " (it would overlap the track)" : " (the road's own sidewalk)"));
                    continue;
                }
                if (way.Semantics.IsBridge) Note(p.Way, "a path bridge, built at ground level");
                kept.Add(p);
            }

            // Pieces left with an open end inside a collapsed roundabout once the pieces through its ring
            // are gone lead nowhere: left out too, until none is left.
            for (bool changed = zones.Length > 0; changed;)
            {
                var uses = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var p in kept) foreach (string id in new[] { p.Piece.StartEndpoint, p.Piece.EndEndpoint }) uses[id] = (uses.TryGetValue(id, out int n) ? n : 0) + 1;
                bool Stub(string id, RoadPoint at) => uses[id] == 1 && !joinedIds.Contains(id) && ZoneOf(zones, at) >= 0;
                int before = kept.Count;
                foreach (var p in kept.Where(p => Stub(p.Piece.StartEndpoint, p.Piece.Start) || Stub(p.Piece.EndEndpoint, p.Piece.End)).ToList())
                {
                    Note(p.Way, "LEFT:would end on the ring of the roundabout at " + zones[Math.Max(ZoneOf(zones, p.Piece.Start), ZoneOf(zones, p.Piece.End))].Name + ", which the game rebuilds round one junction");
                    kept.Remove(p);
                }
                changed = kept.Count != before;
            }

            // Ticket #92: a ground path node not joined to a road whose outline reaches into a street's is
            // joined to that street (the game flagged 23-27% of such ends: it cannot build a path end
            // against a road's outline). Nodes near raised or lowered paths stay.
            {
                var unchanged = new HashSet<RoadSubmission>(kept.Select(p => p.Piece));
                var gradedIds = new HashSet<string>(kept.Where(p => levels.ContainsKey(p.Way)).SelectMany(p => new[] { p.Piece.StartEndpoint, p.Piece.EndEndpoint }), StringComparer.Ordinal);
                var armsAt = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                for (int i = 0; i < kept.Count; i++)
                {
                    if (levels.ContainsKey(kept[i].Way)) continue;
                    foreach (string id in new[] { kept[i].Piece.StartEndpoint, kept[i].Piece.EndEndpoint })
                    {
                        if (!armsAt.TryGetValue(id, out List<int>? l)) armsAt[id] = l = new List<int>();
                        if (!l.Contains(i)) l.Add(i);
                    }
                }
                // The ground pieces near a raised or lowered path may carry its ramps on to the ground, which
                // a join to a road would stop: nodes within RampReachMetres of one along the paths stay free.
                var rampDistance = gradedIds.ToDictionary(id => id, id => 0d, StringComparer.Ordinal);
                var queue = new Queue<string>(gradedIds);
                while (queue.Count > 0)
                {
                    string id = queue.Dequeue();
                    if (!armsAt.TryGetValue(id, out List<int>? next)) continue;
                    foreach (int i in next)
                    {
                        RoadSubmission q = kept[i].Piece;
                        string other = q.StartEndpoint == id ? q.EndEndpoint : q.StartEndpoint;
                        double d = rampDistance[id] + RoadsFinish.LengthOf(q);
                        if (d > RampReachMetres || rampDistance.TryGetValue(other, out double known) && known <= d) continue;
                        rampDistance[other] = d;
                        queue.Enqueue(other);
                    }
                }
                gradedIds.UnionWith(rampDistance.Keys);
                bool Street(int r) => r < streetCount && index.Roads[r].Level == 0;
                string? OnOutline(RoadSubmission piece, long way)
                {
                    Sampled again = Along(piece, types[way].Width / 2d, index, withSidewalks, zones, water, joinedIds);
                    if (again.Samples == 0 || again.Overlap < InsideRoadShare * again.Samples) return null;
                    return "runs on the outline of " + again.OverlapRoad + (trackFeatures.Contains(again.OverlapRoad) ? " (it would overlap the track)" : " (the road's own sidewalk)");
                }
                var moves = new Dictionary<string, End>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, List<int>> node in armsAt.OrderBy(n => n.Key, StringComparer.Ordinal))
                {
                    if (joinedIds.Contains(node.Key) || gradedIds.Contains(node.Key)) continue;
                    RoadSubmission first = kept[node.Value[0]].Piece;
                    RoadPoint at = first.StartEndpoint == node.Key ? first.Start : first.End;
                    double half = node.Value.Max(i => types[kept[i].Way].Width / 2d);
                    RoadIndex.Hit? hit = index.Nearest(at, index.MaxHalfWidth + half + PathClashes.ReachMetres, Street);
                    if (hit == null || hit.Value.Distance > index.HalfWidths[hit.Value.Road] + half + PathClashes.ReachMetres) continue;
                    End? end = JoinRoad(hit.Value, at, index, attachments, zones);
                    if (end == null) continue;
                    moves[node.Key] = end;
                    joinedIds.Add(end.Id);
                }
                if (moves.Count > 0)
                {
                    var snapped = new List<(RoadSubmission Piece, long Way, PathClass Class)>(kept.Count);
                    foreach (var p in kept)
                    {
                        RoadSubmission q = p.Piece;
                        bool s = moves.TryGetValue(q.StartEndpoint, out End? ms), e = moves.TryGetValue(q.EndEndpoint, out End? me);
                        if (levels.ContainsKey(p.Way) || !s && !e) { snapped.Add(p); continue; }
                        RoadPoint Shift(RoadPoint v, RoadPoint from, End to) => new RoadPoint(v.X + to.At.X - from.X, v.Z + to.At.Z - from.Z);
                        var r = new RoadSubmission(q.Feature, q.SourceId, q.PieceId, q.PrefabId, s ? ms!.Id : q.StartEndpoint, e ? me!.Id : q.EndEndpoint,
                            s ? ms!.At : q.Start, s ? Shift(q.Control1, q.Start, ms!) : q.Control1, e ? Shift(q.Control2, q.End, me!) : q.Control2, e ? me!.At : q.End, q.Name);
                        foreach (End? m in new[] { s ? ms : null, e ? me : null })
                            if (m != null && m.Moved > PathClashes.ReachMetres) Note(p.Way, "an end was moved " + m.Moved.ToString("0", CultureInfo.InvariantCulture) + " m onto a road it reached (" + m.RoadFeature + ")");
                        if (r.StartEndpoint == r.EndEndpoint || RoadsFinish.LengthOf(r) < 0.5)
                        {
                            Note(p.Way, "LEFT:a piece between two ends joined to the same road point (it reached the road at both)");
                            continue;
                        }
                        // Moved onto the road, the piece may now lie on its outline for most of its length.
                        if (OnOutline(r, p.Way) is string why)
                        {
                            Note(p.Way, "LEFT:" + why);
                            continue;
                        }
                        snapped.Add((r, p.Way, p.Class));
                    }
                    kept = snapped;
                }
                progress?.Report("Paths: joined " + moves.Count.ToString(CultureInfo.InvariantCulture) + " path ends reaching a road's outline to the road");

                // A ground dead end against another path's outline is joined to that path (the game
                // flagged 29-41% of them in San Francisco and Monaco).
                kept = JoinDeadEnds(kept, w => types[w].Width / 2d, w => Minimum(types[w].Width, types[w].MinEdge), w => levels.ContainsKey(w), id => joinedIds.Contains(id) || gradedIds.Contains(id), OnOutline, Note, out int deadEndsJoined);
                progress?.Report("Paths: joined " + deadEndsJoined.ToString(CultureInfo.InvariantCulture) + " path dead ends reaching another path to it");

                // A moved piece now between the same two junctions as another, within a path's width of it, would be built over it.
                var byPair = new Dictionary<(string, string), List<RoadSubmission>>();
                (string, string) Pair(RoadSubmission q) => string.CompareOrdinal(q.StartEndpoint, q.EndEndpoint) < 0 ? (q.StartEndpoint, q.EndEndpoint) : (q.EndEndpoint, q.StartEndpoint);
                foreach (var p in kept.Where(p => !levels.ContainsKey(p.Way)))
                {
                    if (!byPair.TryGetValue(Pair(p.Piece), out List<RoadSubmission>? l)) byPair[Pair(p.Piece)] = l = new List<RoadSubmission>();
                    l.Add(p.Piece);
                }
                var overlaid = new HashSet<RoadSubmission>();
                foreach (var p in kept.Where(p => !levels.ContainsKey(p.Way) && !unchanged.Contains(p.Piece)))
                {
                    RoadPoint m = RoadsFinish.PointAt(p.Piece, 0.5);
                    double half = types[p.Way].Width / 2d;
                    if (byPair[Pair(p.Piece)].Any(o => !ReferenceEquals(o, p.Piece) && !overlaid.Contains(o) && Distance(RoadsFinish.PointAt(o, 0.5), m) <= 2 * half)) overlaid.Add(p.Piece);
                }
                foreach (var p in kept.Where(p => overlaid.Contains(p.Piece))) Note(p.Way, "LEFT:a piece running on another path between the same two junctions (built once)");
                kept = kept.Where(p => !overlaid.Contains(p.Piece)).ToList();
            }

            var minimum = types.Values.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => Minimum(g.First().Width, g.First().MinEdge), StringComparer.Ordinal);
            var oneWayPrefabs = new HashSet<string>(types.Values.Where(t => t.OneWay).Select(t => t.PrefabId), StringComparer.Ordinal);
            var halfWidths = types.Values.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Width / 2d, StringComparer.Ordinal);

            // Ticket #84: ground pieces shorter than the game's shortest path are joined to the path they
            // continue at a joint (the game flags most of them and they cannot be forced: SF Everything
            // 2141335f, 3,188 short pieces, ~960 not built). Lowered and raised ways keep their pieces.
            step.Dispose();
            step = PlanTiming.Time(Feature, "short pieces, junction pairs and joins");
            var keptWays = new HashSet<long>();
            int shortJoined;
            {
                var onGround = kept.Where(p => !levels.ContainsKey(p.Way)).ToList();
                RoadSubmission?[] joinedPieces = ShortPieces.Join(onGround.Select(p => p.Piece).ToList(), s => minimum[s.PrefabId], s => halfWidths[s.PrefabId],
                    id => joinedIds.Contains(id), s => oneWayPrefabs.Contains(s.PrefabId), out var joins);
                shortJoined = joins.Count;
                for (int i = 0; i < onGround.Count; i++)
                {
                    if (joinedPieces[i] != null) continue;
                    // The way keeps its report entry: its piece is built as part of the path it continues.
                    keptWays.Add(onGround[i].Way);
                    var j = joins.Last(x => x.Short == i);
                    if (j.Into.SourceId != onGround[i].Piece.SourceId)
                        Note(onGround[i].Way, "its " + RoadsFinish.LengthOf(onGround[i].Piece).ToString("0.0", CultureInfo.InvariantCulture) + " m piece, shorter than the game's shortest path, was joined to the next path " + j.Into.Feature);
                }
                var byGround = new Dictionary<RoadSubmission, RoadSubmission?>();
                for (int i = 0; i < onGround.Count; i++) byGround[onGround[i].Piece] = joinedPieces[i];
                kept = kept.Where(p => levels.ContainsKey(p.Way) || byGround[p.Piece] != null)
                    .Select(p => levels.ContainsKey(p.Way) ? p : (byGround[p.Piece]!, p.Way, p.Class)).ToList();
            }
            progress?.Report("Paths: joined " + shortJoined.ToString(CultureInfo.InvariantCulture) + " pieces shorter than the game's shortest path to the path they continue");

            // Ticket #86: two path junctions closer than the game's shortest path become one, and paths
            // meeting a road at a shallow angle meet it at a right angle for their last metres (SF
            // Everything, 566859c3: such joins were forced 2-3 times as often as the rest).
            {
                var onGround = kept.Where(p => !levels.ContainsKey(p.Way)).ToList();
                var gradedEnds = new HashSet<string>(kept.Where(p => levels.ContainsKey(p.Way)).SelectMany(p => new[] { p.Piece.StartEndpoint, p.Piece.EndEndpoint }), StringComparer.Ordinal);
                RoadSubmission?[] collapsedPieces = PathJoins.CollapseConnectors(onGround.Select(p => p.Piece).ToList(), s => minimum[s.PrefabId], id => joinedIds.Contains(id) || gradedEnds.Contains(id), out var joinedJunctions);
                for (int i = 0; i < onGround.Count; i++)
                {
                    if (collapsedPieces[i] == null)
                    {
                        // The way is still there: its two junctions are one.
                        keptWays.Add(onGround[i].Way);
                        Note(onGround[i].Way, "LEFT:a " + RoadsFinish.LengthOf(onGround[i].Piece).ToString("0.0", CultureInfo.InvariantCulture)
                            + " m piece between two path junctions, shorter than the game's shortest path (the two junctions were joined into one)");
                    }
                    else if (!ReferenceEquals(collapsedPieces[i], onGround[i].Piece))
                    {
                        double moved = Math.Max(Distance(collapsedPieces[i]!.Start, onGround[i].Piece.Start), Distance(collapsedPieces[i]!.End, onGround[i].Piece.End));
                        if (moved > 1d) Note(onGround[i].Way, "an end was moved " + moved.ToString("0", CultureInfo.InvariantCulture) + " m to the next path junction");
                    }
                }

                // Ticket #103: every join on a ground road or track node (between a road's ends, at its
                // dead end or at a junction) under 75 degrees, kept where the shape model clears a fold.
                List<RoadSubmission> held = PathClashes.SplitAtJoins(roadSubs.Where(r => r.Level == 0), attachments);
                RoadSubmission?[] squaredPieces = PathJoins.SquareRoadJoins(collapsedPieces, held, GameShape.Nets(catalogue), out var squared);
                foreach (var j in squared)
                    Note(onGround[j.Index].Way, "turned to meet " + j.Road + " at a right angle for its last metres (mapped at " + j.Degrees.ToString("0", CultureInfo.InvariantCulture) + " degrees)");
                var byGround = new Dictionary<RoadSubmission, RoadSubmission?>();
                for (int i = 0; i < onGround.Count; i++) byGround[onGround[i].Piece] = squaredPieces[i];
                kept = kept.Where(p => levels.ContainsKey(p.Way) || byGround[p.Piece] != null)
                    .Select(p => levels.ContainsKey(p.Way) ? p : (byGround[p.Piece]!, p.Way, p.Class)).ToList();
                // A piece repeating another between the same two junctions is built once.
                bool[] doubles = PathJoins.Doubles(kept.Select(p => p.Piece).ToList());
                var single = new List<(RoadSubmission Piece, long Way, PathClass Class)>(kept.Count);
                for (int i = 0; i < kept.Count; i++)
                {
                    if (!doubles[i] || levels.ContainsKey(kept[i].Way)) { single.Add(kept[i]); continue; }
                    keptWays.Add(kept[i].Way);
                    Note(kept[i].Way, "LEFT:a piece running on another path between the same two junctions (built once)");
                }
                kept = single;
                progress?.Report("Paths: joined " + joinedJunctions.Count.ToString(CultureInfo.InvariantCulture) + " pairs of path junctions closer than the game's shortest path, squared "
                    + squared.Count.ToString(CultureInfo.InvariantCulture) + " shallow joins on roads");
            }

            // Dead-end pieces shorter than the game's shortest path are left out (ticket #84: the whole
            // minimum, was half; the game cannot build or force them), again until none is left.
            var final = new List<(RoadSubmission Piece, long Way, PathClass Class)>(kept);
            for (bool changed = true; changed;)
            {
                var usage = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var p in final) foreach (string id in new[] { p.Piece.StartEndpoint, p.Piece.EndEndpoint }) usage[id] = (usage.TryGetValue(id, out int n) ? n : 0) + 1;
                bool Joined(string id) => usage[id] > 1 || joinedIds.Contains(id);
                int before = final.Count;
                final = final.Where(p =>
                {
                    bool deadEnd = !Joined(p.Piece.StartEndpoint) || !Joined(p.Piece.EndEndpoint);
                    if (!deadEnd || levels.ContainsKey(p.Way) || RoadsFinish.LengthOf(p.Piece) >= minimum[p.Piece.PrefabId]) return true;
                    Note(p.Way, "LEFT:a dead-end piece shorter than the game's shortest path");
                    return false;
                }).ToList();
                changed = final.Count != before;
            }

            // One entry per path way, before the water and map-edge cuts amend it.
            keptWays.UnionWith(final.Select(p => p.Way));
            foreach (long way in readable.OrderBy(w => w))
            {
                var t = types[way];
                List<string> wayNotes = notesByWay.TryGetValue(way, out List<string>? l) ? l : new List<string>();
                string[] leftNotes = wayNotes.Where(n => n.StartsWith("LEFT:", StringComparison.Ordinal)).Select(n => n.Substring(5)).ToArray();
                string[] others = wayNotes.Where(n => !n.StartsWith("LEFT:", StringComparison.Ordinal)).ToArray();
                string feature = FeatureName(pathWays[way].Way);
                if (!keptWays.Contains(way))
                {
                    string why = leftNotes.Length > 0 ? string.Join("; ", leftNotes) : "no piece of it could be planned";
                    // A path tunnel brought to the ground and then left out there says both.
                    if (surfaced.TryGetValue(way, out string? up)) why = up.Substring(0, up.IndexOf(" but ", StringComparison.Ordinal)) + ", not lowered as it passes under no planned road, track or water; on the ground: " + why;
                    report.Add(new ReportEntry(Outcome.Skipped, feature, why));
                    continue;
                }
                var reasons = new List<string>();
                if (t.Approximation.Length > 0) reasons.Add(t.Approximation);
                reasons.AddRange(others);
                if (leftNotes.Length > 0) reasons.Add("pieces were left out: " + string.Join("; ", leftNotes));
                report.Add(new ReportEntry(reasons.Count == 0 ? Outcome.Built : Outcome.Approximated, feature, string.Join("; ", reasons)));
            }
            foreach (var pair in leftOut.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                string count = pair.Value.Count.ToString(CultureInfo.InvariantCulture) + (pair.Value.Count == 1 ? " way" : " ways");
                report.Add(new ReportEntry(Outcome.Skipped, pair.Key, count + ": " + pair.Value.Reason, pair.Value.Count));
            }
            if (outside > 0)
                report.Add(new ReportEntry(Outcome.Skipped, "Paths outside the map", outside.ToString(CultureInfo.InvariantCulture) + " paths lie entirely outside the map", outside));

            step.Dispose();
            step = PlanTiming.Time(Feature, "bridges, tunnels and finish");
            Func<double, double, double>? ground = terrain == null ? null : new Func<double, double, double>(terrain.HeightAt);
            var byPrefab = catalogue.Paths.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (Width: g.First().WidthMeters, MinEdge: g.First().MinimumEdgeLengthMeters ?? 0d), StringComparer.Ordinal);
            var planned = new RoadsPlan(final.Select(p => p.Piece));
            if (levels.Count > 0 && final.Any(p => levels.ContainsKey(p.Way)))
                planned = GradeSeparate(planned, final.Where(p => levels.ContainsKey(p.Way)).GroupBy(p => p.Piece.SourceId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => levels[g.First().Way], StringComparer.Ordinal),
                    catalogue, ground, water, report, progress, roadSubs.Where(s => s.Level == 0).ToArray(), attachments);
            if (ground != null) planned = FollowTerrain(planned, catalogue, ground, report, progress);
            RoadsPlan network = PathsFinish.Run(planned, catalogue, water, report, ground, request.MapSizeMetres,
                s => byPrefab.TryGetValue(s.PrefabId, out var t) ? (Minimum(t.Width, t.MinEdge), t.Width) : ((double, double)?)null);
            network.ForceInvalidShape = request.ForceInvalidShape;
            network.ForceNotEnoughClearance = request.ForceNotEnoughClearance;
            network.Source = fromTiles ? RoadSource.MapTiles : RoadSource.OpenStreetMap;
            if (fromTiles) RoadSources.MarkFromTiles(report, firstEntry, "path ", RoadSources.TilesPathReason);

            // Attachments whose path pieces were all left out are not handed over.
            var used = new HashSet<string>(network.Submissions.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }), StringComparer.Ordinal);
            PathAttachment[] live = attachments.Where(a => used.Contains(a.Endpoint)).ToArray();
            step.Dispose();
            progress?.Report("Paths: " + network.Submissions.Count.ToString(CultureInfo.InvariantCulture) + " path pieces planned, " + live.Length.ToString(CultureInfo.InvariantCulture) + " joins on roads");
            return new PathsPlan(network, live)
            {
                SourceTruth = (graph, context, graph.Edges.Where(e => pathWays.ContainsKey(e.SourceWayId)).ToArray())
            };
        }

        /// <summary>The prefab widths of a plan's path pieces, for tree corridors.</summary>
        public static double WidthOf(RoadSubmission s, RoadCatalogue catalogue)
        {
            foreach (PathType t in catalogue.Paths) if (t.PrefabId == s.PrefabId) return t.WidthMeters;
            foreach (RoadType t in catalogue.Types) if (t.PrefabId == s.PrefabId) return t.WidthMeters;
            return 4d;
        }

        /// <summary>
        /// The steepest ramp planned on a raised or lowered path, per metre. The game refuses a path
        /// steeper than its prefab's NetGeometryData.m_MaxSlopeSteepness (NetGeometryPrefab default
        /// 0.2, Game.dll 1.6.4f1; per prefab unknown offline): 12% keeps well within it.
        /// </summary>
        public const double PathGrade = 0.12d;

        /// <summary>
        /// A path tunnel's surface below the ground, a water bed or the road surface above it: 0.5 m
        /// more than the 6 m at which the game builds a pathway as a tunnel (3 x its
        /// NetGeometryData.m_ElevationLimit, which NetInitializeSystem sets to 2 m for every pathway,
        /// against 4 m for roads; NetToolSystem: requireUnderground at elevation &lt;= -3 x the limit).
        /// </summary>
        public const double TunnelDepthMetres = 6.5d;

        /// <summary>
        /// A path bridge's surface above planned water: 0.5 m more than the 4 m (2 x the pathway
        /// elevation limit) at which the game builds a pathway as elevated, on pillars, and keeps a
        /// course over water (CourseSplitSystem: twice the elevation limit over water).
        /// </summary>
        public const double WaterClearanceMetres = 4.5d;

        /// <summary>How far a path tunnel may stand above the ground where nothing is above it: under the pathway's 2 m elevation limit (#75's rule for paths).</summary>
        public const double AboveGroundMetres = 1.5d;

        /// <summary>The elevation from which the game builds a pathway as elevated (2 x its 2 m m_ElevationLimit), and from which an elevated-only bridge prefab stands.</summary>
        public const double ElevatedMetres = 4d;

        /// <summary>
        /// Path bridges and tunnels: over a road or track the roads' clearance (the game's clearance
        /// check is the road's height range beneath), over water and under things the pathway's own
        /// limits, ramps at <see cref="PathGrade"/>, never down a road.
        /// </summary>
        internal static readonly GradeRules Rules = new GradeRules("Paths", Bridges.RoadClearanceMetres, WaterClearanceMetres, TunnelDepthMetres, AboveGroundMetres, PathGrade, true, true);

        // The level of each path way to raise or lower: tunnels and paths below ground (negative), and
        // bridges whose line crosses a planned road or track (away from its own ends) or water (positive).
        // Ticket #95: a path tunnel (or a path mapped below ground) is lowered only where it passes under a
        // planned ground-level road or track, or water, away from its own ends, as a bridge is raised only
        // over one. Anywhere else (footpaths and stairs in the rock, covered passages, a path under a
        // building or another path) it is built on the ground surface, reported approximated: lowered, it
        // and the paths ramping down to it were cut into the slope as walled trenches (Monaco's Rock:
        // tunnels under garden footways sank to 15 m and dug 9-piece switchbacks 12 m deep).
        private static Dictionary<long, int> GradeLevels(IEnumerable<TransportWay> ways, TransportGraphEdge[] edges, MapCoordinateContext context, RoadIndex index, WaterPlan? water,
            Dictionary<long, string> surfaced)
        {
            var result = new Dictionary<long, int>();
            var byWay = edges.ToLookup(e => e.SourceWayId);
            foreach (TransportWay way in ways)
            {
                int layer = way.Semantics.Layer ?? 0;
                if (IsUnderground(way))
                {
                    if (byWay[way.OsmWayId].Any(e => Crosses(e, groundOnly: true))) result[way.OsmWayId] = Math.Min(-1, layer);
                    else surfaced[way.OsmWayId] = UndergroundNote(way);
                    continue;
                }
                bool covered = Tunnels.IsCoveredAbove(way);
                if (!way.Semantics.IsBridge && !covered) continue;
                if (byWay[way.OsmWayId].Any(e => Crosses(e, groundOnly: false))) result[way.OsmWayId] = Math.Max(1, layer);
                else if (covered) surfaced[way.OsmWayId] = "mapped as a tunnel on a positive layer (a covered way in a building above the ground) but passes over no planned road, track or water: built on the ground surface";
            }
            return result;

            // Whether an edge's line passes over (under) water or a planned road's outline away from its own ends.
            bool Crosses(TransportGraphEdge e, bool groundOnly)
            {
                var line = e.Shape.Select(p => Cs2(context, p.Coordinate)).ToList();
                RoadPoint first = line[0], last = line[line.Count - 1];
                for (int i = 0; i + 1 < line.Count; i++)
                {
                    double length = Distance(line[i], line[i + 1]);
                    int n = Math.Max(1, (int)Math.Ceiling(length / SampleMetres));
                    for (int k = 0; k <= n; k++)
                    {
                        double f = k / (double)n;
                        var p = new RoadPoint(line[i].X + (line[i + 1].X - line[i].X) * f, line[i].Z + (line[i + 1].Z - line[i].Z) * f);
                        if (water != null && water.IsWaterAt(p.X, p.Z)) return true;
                        int road = index.Covering(p, 0d, groundOnly);
                        if (road < 0) continue;
                        double away = index.HalfWidths[road] + KerbMetres;
                        if (Distance(p, first) > away && Distance(p, last) > away) return true;
                    }
                }
                return false;
            }
        }

        private static string UndergroundNote(TransportWay way)
        {
            string how = way.Semantics.IsTunnel ? "mapped in a tunnel (tunnel=" + way.Semantics.Tunnel + ")"
                : string.Equals(Tag(way, "location"), "underground", StringComparison.OrdinalIgnoreCase) ? "mapped underground (location=underground)"
                : "mapped below ground (layer=" + way.Semantics.LayerRaw + ")";
            return how + " but passes under no planned road, track or water: built on the ground surface (lowered, the game would cut it into the slope with retaining walls)";
        }

        // Raises the path bridges over the roads, tracks and water they cross and lowers the path
        // tunnels under them, with the roads' grade-separation machinery (Bridges) and the paths'
        // rules. The roads and ground tracks are beneath, split where paths join them between their
        // ends, so such a join stays at the ground; they are never moved and never ramps.
        private static RoadsPlan GradeSeparate(RoadsPlan plan, Dictionary<string, int> levels, RoadCatalogue catalogue, Func<double, double, double>? ground, WaterPlan? water,
            List<ReportEntry> report, IProgress<string>? progress, RoadSubmission[] roads, List<PathAttachment> attachments)
        {
            var at = attachments.GroupBy(a => a.Road).ToDictionary(g => g.Key, g => g.OrderBy(a => a.RoadT).ToList());
            var beneath = new List<RoadSubmission>();
            foreach (RoadSubmission r in roads)
            {
                if (!at.TryGetValue(r, out List<PathAttachment>? joins)) { beneath.Add(r); continue; }
                double t0 = 0; string from = r.StartEndpoint;
                foreach (PathAttachment a in joins.Where(a => a.RoadT > 1e-6 && a.RoadT < 1 - 1e-6))
                {
                    beneath.Add(RoadsFinish.Segment(r, t0, a.RoadT, from, a.Endpoint));
                    t0 = a.RoadT; from = a.Endpoint;
                }
                beneath.Add(RoadsFinish.Segment(r, t0, 1d, from, r.EndEndpoint));
            }
            var joint = new RoadCatalogue(catalogue.GameVersion, catalogue.Types.Concat(catalogue.Paths.Where(p => !catalogue.Types.Any(t => t.PrefabId == p.PrefabId)).Select(p =>
                new RoadType(p.PrefabId, p.WidthMeters, 0, 0, false, false, p.BuildsOnGround, false, 0, 0, null, 0, p.MinimumEdgeLengthMeters))), catalogue.ProvisionalNote, catalogue.Tracks, catalogue.Paths, catalogue.PathsProvisionalNote);
            RoadsPlan result = Bridges.Plan(plan, levels, joint, ground, water, report, progress, beneath, Rules);
            UseBridgePrefabs(result, catalogue, report);
            return result;
        }

        /// <summary>
        /// The game's elevated-only bridge paths (Arc, Cable Stayed, Covered ... bridges: RequireElevated,
        /// with straight edges of 0.6 to 1.4 x their segment length, Game.dll NetInitializeSystem for a
        /// Bridge component) where one fits the span: a raised piece crossing a road, track or water,
        /// straight, its length within the bridge's edge lengths, elevated at both ends, and the bridge
        /// carrying what the path carries. Everywhere else the ordinary path is raised, as the game's
        /// own net tool raises it (the same prefab with elevation; NetToolSystem only swaps to a
        /// prefab's PlaceableNetData.m_UndergroundPrefab below ground).
        /// </summary>
        private static void UseBridgePrefabs(RoadsPlan plan, RoadCatalogue catalogue, List<ReportEntry> report)
        {
            PathType[] bridges = catalogue.Paths.Where(t => !t.BuildsOnGround && (t.MinimumEdgeLengthMeters ?? 0) > 0)
                .OrderBy(t => t.MinimumEdgeLengthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal).ToArray();
            if (bridges.Length == 0) return;
            var types = catalogue.Paths.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var notes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions)
            {
                if (s.Level <= 0 || s.Crossings.Count == 0 || !types.TryGetValue(s.PrefabId, out PathType? path) || !path.BuildsOnGround) continue;
                if (s.StartElevationMetres < ElevatedMetres || s.EndElevationMetres < ElevatedMetres || !Straight(s)) continue;
                double length = RoadsFinish.LengthOf(s);
                PathType? fit = bridges.FirstOrDefault(b => Math.Abs(b.WidthMeters - path.WidthMeters) < 0.5
                    && (b.PedestrianLanes ?? 0) > 0 == (path.PedestrianLanes ?? 0) > 0 && (b.BikeForwardLanes ?? 0) > 0 == (path.BikeForwardLanes ?? 0) > 0 && (b.BikeBackwardLanes ?? 0) > 0 == (path.BikeBackwardLanes ?? 0) > 0
                    && length >= b.MinimumEdgeLengthMeters!.Value && length <= b.MinimumEdgeLengthMeters.Value / 0.6 * 1.4);
                if (fit == null) continue;
                s.PrefabId = fit.PrefabId;
                notes[s.Feature] = "its span is the game's " + fit.PrefabId.Substring(fit.PrefabId.IndexOf(':') + 1);
            }
            for (int i = 0; i < report.Count; i++)
                if (notes.TryGetValue(report[i].Feature, out string? note) && report[i].Outcome != Outcome.Skipped)
                    report[i] = new ReportEntry(report[i].Outcome, report[i].Feature, report[i].Reason + (report[i].Reason.Length > 0 ? "; " : string.Empty) + note, report[i].Count);
        }

        /// <summary>
        /// Ticket #95: ground path pieces the game would stand over a steep slope (or cut into one) are cut
        /// into shorter pieces that follow the terrain (<see cref="PathTerrain"/>); what the game would still
        /// build off the ground is reported, as an approximation, on the way's entry.
        /// </summary>
        private static RoadsPlan FollowTerrain(RoadsPlan plan, RoadCatalogue catalogue, Func<double, double, double> ground, List<ReportEntry> report, IProgress<string>? progress)
        {
            var types = catalogue.Paths.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var result = new List<RoadSubmission>(plan.Submissions.Count);
            var byFeature = new Dictionary<string, (int Cut, int Parts, int High, double Highest, int Low, double Lowest, double Slope, int Left, double LeftMetres, double Steepest, double LeftOff)>(StringComparer.Ordinal);
            var kept = new HashSet<string>(StringComparer.Ordinal);
            int cut = 0, parts = 0, high = 0, low = 0, left = 0;
            foreach (RoadSubmission s in plan.Submissions)
            {
                if (s.Level != 0 || !types.TryGetValue(s.PrefabId, out PathType? type) || !type.BuildsOnGround) { result.Add(s); kept.Add(s.Feature); continue; }
                double slope = type.MaxSlope ?? PathTerrain.DefaultSlope;
                PathTerrain.Outcome o = PathTerrain.Follow(s, type.WidthMeters / 2d, slope, Minimum(type.WidthMeters, type.MinimumEdgeLengthMeters ?? 0d), ground);
                result.AddRange(o.Parts);
                if (o.Parts.Count > 0) kept.Add(s.Feature);
                bool tooHigh = o.High >= PathTerrain.ElevationLimitMetres, tooLow = o.Low <= -PathTerrain.ElevationLimitMetres;
                if (!o.Cut && !tooHigh && !tooLow && o.LeftOut.Count == 0) continue;
                byFeature.TryGetValue(s.Feature, out var f);
                byFeature[s.Feature] = (f.Cut + (o.Cut ? 1 : 0), f.Parts + (o.Cut ? o.Parts.Count + o.LeftOut.Count : 0), f.High + (tooHigh ? 1 : 0), Math.Max(f.Highest, tooHigh ? o.High : 0d),
                    f.Low + (tooLow ? 1 : 0), Math.Min(f.Lowest, tooLow ? o.Low : 0d), slope,
                    f.Left + o.LeftOut.Count, f.LeftMetres + o.LeftOut.Sum(RoadsFinish.LengthOf), Math.Max(f.Steepest, o.SteepestLeftOut), Math.Max(f.LeftOff, o.LeftOutOff));
                if (o.Cut) { cut++; parts += o.Parts.Count + o.LeftOut.Count; }
                if (tooHigh) high++;
                if (tooLow) low++;
                left += o.LeftOut.Count;
            }
            if (byFeature.Count == 0) return plan;
            string M(double v) => v.ToString("0.0", CultureInfo.InvariantCulture) + " m";
            for (int i = 0; i < report.Count; i++)
            {
                if (report[i].Outcome == Outcome.Skipped || !byFeature.TryGetValue(report[i].Feature, out var f)) continue;
                var notes = new List<string>();
                string pieces(int n) => n == 1 ? "1 piece" : n.ToString(CultureInfo.InvariantCulture) + " pieces";
                if (f.Cut > 0)
                    notes.Add("followed the terrain: " + pieces(f.Cut) + " steeper than the game keeps a path (" + (f.Slope * 100d).ToString("0", CultureInfo.InvariantCulture)
                        + "% along its course) cut into " + f.Parts.ToString(CultureInfo.InvariantCulture) + " shorter pieces so the game builds them on the ground");
                if (f.High > 0)
                    notes.Add(pieces(f.High) + " too steep for the game to follow: it stands them up to " + M(f.Highest) + " over the slope (raised, with a retaining wall)");
                if (f.Low > 0)
                    notes.Add(pieces(f.Low) + " across a slope so steep the game cuts them up to " + M(-f.Lowest) + " into it (a retaining wall on the uphill side)");
                string? steep = null;
                if (f.Left > 0)
                    steep = (f.Left == 1 ? "a stretch of " : f.Left.ToString(CultureInfo.InvariantCulture) + " stretches, ") + M(f.LeftMetres) + (f.Left == 1 ? "" : " in all,")
                        + " at up to " + (f.Steepest * 100d).ToString("0", CultureInfo.InvariantCulture) + "% grade, steeper than the game lays a path on the ground (it keeps a path within "
                        + (f.Slope * 100d).ToString("0", CultureInfo.InvariantCulture) + "% of the terrain between samples and its ends within 45 degrees, so it would stand up to "
                        + M(f.LeftOff) + " over the slope behind a retaining wall)";
                ReportEntry e = report[i];
                if (!kept.Contains(e.Feature))
                {
                    // Nothing of the way is left on the map.
                    report[i] = new ReportEntry(Outcome.Skipped, e.Feature, "left out: " + (steep ?? string.Join("; ", notes)), e.Count);
                    continue;
                }
                if (steep != null) notes.Add("pieces were left out: " + steep);
                report[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome, e.Feature, e.Reason + (e.Reason.Length > 0 ? "; " : string.Empty) + string.Join("; ", notes), e.Count);
            }
            progress?.Report("Paths: cut " + cut.ToString(CultureInfo.InvariantCulture) + " steep ground pieces into " + parts.ToString(CultureInfo.InvariantCulture) + " that follow the terrain (joints bent "
                + PathTerrain.JointBendDegrees.ToString("0", CultureInfo.InvariantCulture) + " degrees so the game keeps them); "
                + high.ToString(CultureInfo.InvariantCulture) + " still stand over the slope, " + low.ToString(CultureInfo.InvariantCulture) + " are cut into it, "
                + left.ToString(CultureInfo.InvariantCulture) + " steeper than " + (PathTerrain.MaxGrade * 100d).ToString("0", CultureInfo.InvariantCulture) + "% left out");
            return new RoadsPlan(result, plan.JunctionsMerged, plan.DividedRoadsMerged, plan.DividedRoadsLeft, plan.BridgesPlanned, plan.BridgesSkipped, plan.TunnelsPlanned, plan.TunnelsSkipped);
        }

        // A piece whose control points lie within 0.25 m of its chord: the bridge prefabs have straight edges.
        private static bool Straight(RoadSubmission s)
        {
            double dx = s.End.X - s.Start.X, dz = s.End.Z - s.Start.Z, l = Math.Sqrt(dx * dx + dz * dz);
            if (l <= 0) return false;
            double Off(RoadPoint p) => Math.Abs((p.X - s.Start.X) * dz - (p.Z - s.Start.Z) * dx) / l;
            return Off(s.Control1) <= 0.25 && Off(s.Control2) <= 0.25;
        }

        private static string LevelNote(DetailLevel level) =>
            level == DetailLevel.MainRoads ? "only cycle and shared paths on international, national and regional cycle routes"
            : level == DetailLevel.Streets ? "cycle and shared paths, pedestrian streets, and footpaths and steps that have a name, are on a walking route or link streets"
            : "every footpath, cycle path, shared path, pedestrian street and steps, private paths included";

        // Ways that are never planned as paths, with the summary they are counted under.
        private static string? Excluded(TransportWay way, out string reason)
        {
            string highway = way.Semantics.Highway;
            string sub = Tag(way, highway);
            if (highway == "sidewalk" || sub == "sidewalk" || Tag(way, "footway") == "sidewalk")
            {
                reason = "the roads carry their own sidewalks";
                return "Sidewalks drawn as their own lines";
            }
            if (highway == "crossing" || sub == "crossing" || sub == "traffic_island" || Tag(way, "footway") == "crossing")
            {
                reason = "the game draws crossings at the road junctions";
                return "Crossings drawn as their own lines";
            }
            if (highway == "corridor" || Tag(way, "indoor").Length > 0 && Tag(way, "indoor") != "no")
            {
                reason = "indoor corridors are inside buildings";
                return "Indoor corridors";
            }
            if (highway == "bridleway")
            {
                reason = "the game has no paths for horses";
                return "Bridleways";
            }
            reason = string.Empty;
            return null;
        }

        // Bike-only only where pedestrians may not use the way (foot=no, or a footway of its own is
        // mapped beside it); a cycleway walkers may use, or a path designated for bikes, is shared.
        // Everything else pedestrians use is a footpath.
        internal static PathClass Classify(TransportWay way, bool? footOnCycleway)
        {
            string foot = Tag(way, "foot"), bicycle = Tag(way, "bicycle");
            switch (way.Semantics.Highway)
            {
                case "pedestrian": return PathClass.PedestrianStreet;
                case "steps": return PathClass.Steps;
                case "cycleway":
                    if (foot == "no" || foot == "use_sidepath" || foot == "private") return PathClass.Cycle;
                    if (foot == "yes" || foot == "designated" || foot == "permissive" || Tag(way, "segregated") == "no") return PathClass.Shared;
                    if (Tag(way, "footway") == "separate" || way.Tags.Any(t => t.Key.StartsWith("sidewalk", StringComparison.Ordinal) && t.Value == "separate")) return PathClass.Cycle;
                    return footOnCycleway == false ? PathClass.Cycle : PathClass.Shared;
                default: return bicycle == "designated" ? (foot == "no" ? PathClass.Cycle : PathClass.Shared) : PathClass.Foot;
            }
        }

        private static bool IsPrivate(TransportWay way)
        {
            string access = way.Semantics.Access, foot = Tag(way, "foot");
            return foot == "private" || foot == "no" && way.Semantics.Highway != "cycleway" && Tag(way, "bicycle") != "designated"
                || (access == "private" || access == "no") && foot != "yes" && foot != "designated" && foot != "permissive";
        }

        private static bool IsUnderground(TransportWay way) =>
            (way.Semantics.IsTunnel && !Tunnels.IsCoveredAbove(way) && !string.Equals(way.Semantics.Tunnel, "building_passage", StringComparison.OrdinalIgnoreCase))
            || (!way.Semantics.IsBridge && way.Semantics.Layer.HasValue && way.Semantics.Layer.Value < 0)
            || string.Equals(Tag(way, "location"), "underground", StringComparison.OrdinalIgnoreCase);

        // Ways on main cycle routes, and ways on any walking or cycling route.
        private static (HashSet<long> MainCycle, HashSet<long> Routed) Routes(TransportDataset dataset)
        {
            var main = new HashSet<long>();
            var routed = new HashSet<long>();
            foreach (TransportRelation r in dataset.Relations)
            {
                if (!WalkingRoutes.Contains(r.Semantics.Route)) continue;
                bool isMain = r.Semantics.Route == "bicycle" && MainCycleNetworks.Contains(r.Semantics.Network);
                foreach (TransportRelationMember m in r.OrderedMembers)
                {
                    if (m.MemberType != TransportRelationMemberType.Way) continue;
                    routed.Add(m.Reference);
                    if (isMain) main.Add(m.Reference);
                }
            }
            return (main, routed);
        }

        // The type a path way is built with: a pedestrian street gets the game's pedestrian street road.
        private static (string PrefabId, double Width, double MinEdge, bool OneWay, string Approximation)? TypeOf(RoadCatalogue catalogue, TransportWay way, PathClass cls)
        {
            double? width = Width(way.Semantics.Width);
            // A pedestrian street (pedestrian priority) gets the wide footpath.
            if (cls == PathClass.PedestrianStreet) width = Math.Max(width ?? 0d, WidePathMetres);
            PathKind kind = cls == PathClass.Cycle ? PathKind.Cycle : cls == PathClass.Shared ? PathKind.Shared : cls == PathClass.Steps ? PathKind.Steps : PathKind.Foot;
            bool oneWay = (kind == PathKind.Cycle || kind == PathKind.Shared)
                && (way.Semantics.Oneway == TransportOnewayDirection.Forward || way.Semantics.Oneway == TransportOnewayDirection.Reverse || Tag(way, "oneway:bicycle") == "yes");
            PathTypeChoice? choice = PathTypes.Choose(catalogue.Paths, kind, oneWay, width);
            if (choice == null) return null;
            string approximation = choice.Approximation;
            return (choice.Type.PrefabId, choice.Type.WidthMeters, choice.Type.MinimumEdgeLengthMeters ?? 0d, choice.Type.BikeOneWay, approximation);
        }

        private static double Minimum(double width, double minEdge) => 2d * (Math.Max(width / 2d, Math.Max(minEdge, PathHalfWidthMetres)) + LengthBufferMetres);

        private static double? Width(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string number = new string(value.Trim().TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
            return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double w) && w > 0 && w < 50 ? w : (double?)null;
        }

        private sealed class End
        {
            public End(string id, RoadPoint at, double moved, string roadFeature) { Id = id; At = at; Moved = moved; RoadFeature = roadFeature; }
            public string Id { get; }
            public RoadPoint At { get; }
            public double Moved { get; }
            public string RoadFeature { get; }
        }

        // Where a path node ends up: on a road's endpoint, on a road piece (an attachment), or where it is.
        // Pieces from index streetCount on are ground-level tracks: a path joins one only at a node it shares with it.
        private static End Resolve(TransportGraphNode node, RoadPoint p, bool deadEnd, Dictionary<string, RoadPoint> roadEnds, HashSet<long> roadNodes, RoadIndex index, int streetCount,
            List<PathAttachment> attachments, Zone[] zones, bool gradedOnly = false)
        {
            if (node.SourceNodeId.HasValue)
            {
                string prefix = "osm:node:" + node.SourceNodeId.Value.ToString(CultureInfo.InvariantCulture) + ":family:";
                foreach (string family in new[] { "road", "rail", "tram" })
                    if (roadEnds.TryGetValue(prefix + family, out RoadPoint at) && ZoneOf(zones, at) < 0) return new End(prefix + family, at, Distance(p, at), family == "road" ? "a road junction" : "a track end");
            }
            bool onRoad = node.SourceNodeId.HasValue && roadNodes.Contains(node.SourceNodeId.Value);
            if (gradedOnly && !onRoad) return new End(node.StableId, p, 0, string.Empty);
            // A dead end drawn up to the kerb, and any path node inside a road's outline, join the road.
            RoadIndex.Hit? hit = index.Nearest(p, onRoad ? Math.Max(JoinMetres, index.MaxHalfWidth) : index.MaxHalfWidth + KerbMetres);
            if (hit == null) return new End(node.StableId, p, 0, string.Empty);
            RoadIndex.Hit h = hit.Value;
            if (!onRoad && h.Road >= streetCount) return new End(node.StableId, p, 0, string.Empty);
            RoadSubmission road = index.Roads[h.Road];
            double half = index.HalfWidths[h.Road];
            if (!onRoad && h.Distance > half + (deadEnd ? KerbMetres : 0)) return new End(node.StableId, p, 0, string.Empty);
            if (onRoad && h.Distance > Math.Max(JoinMetres, half)) return new End(node.StableId, p, 0, string.Empty);
            return JoinRoad(h, p, index, attachments, zones) ?? new End(node.StableId, p, 0, string.Empty);
        }

        // Joins a path node at p to the road piece hit: its end when the hit is near one, a join another
        // path already made close by, or a new attachment; null when a collapsed roundabout leaves no place.
        private static End? JoinRoad(RoadIndex.Hit h, RoadPoint p, RoadIndex index, List<PathAttachment> attachments, Zone[] zones)
        {
            RoadSubmission road = index.Roads[h.Road];
            double half = index.HalfWidths[h.Road];

            // Inside a collapsed roundabout the game's ring takes the place of the mapped one: the join
            // moves out along the approach road to just beyond the ring, or is not made (the piece is
            // then left out, never built as a stub ending on the ring).
            int zone = ZoneOf(zones, h.At);
            if (zone >= 0)
            {
                bool outward = Distance(road.End, zones[zone].Centre) >= Distance(road.Start, zones[zone].Centre);
                double moved = -1;
                for (int k = 1; k <= 200 && moved < 0; k++)
                {
                    double t = outward ? h.T + (1 - h.T) * k / 200d : h.T * (1 - k / 200d);
                    if (ZoneOf(zones, RoadsFinish.PointAt(road, t)) < 0) moved = t;
                }
                if (moved < 0) return null;
                RoadPoint at = RoadsFinish.PointAt(road, moved);
                h = new RoadIndex.Hit(h.Road, moved, at, Distance(p, at));
            }

            // Near a piece end: share it, bit for bit.
            double snap = Math.Max(JoinMetres, half + PathHalfWidthMetres);
            if (Distance(h.At, road.Start) <= snap && Distance(h.At, road.Start) <= Distance(h.At, road.End) && ZoneOf(zones, road.Start) < 0) return new End(road.StartEndpoint, road.Start, Distance(p, road.Start), road.Feature);
            if (Distance(h.At, road.End) <= snap && ZoneOf(zones, road.End) < 0) return new End(road.EndEndpoint, road.End, Distance(p, road.End), road.Feature);
            // Another path already joins the piece close by: share that join.
            foreach (PathAttachment a in attachments)
                if (ReferenceEquals(a.Road, road) && Distance(a.Position, h.At) <= JoinMetres) return new End(a.Endpoint, a.Position, Distance(p, a.Position), road.Feature);
            var attachment = new PathAttachment("path-attach:" + h.Road.ToString(CultureInfo.InvariantCulture) + ":" + attachments.Count(a => ReferenceEquals(a.Road, road)).ToString(CultureInfo.InvariantCulture),
                h.At, road.Feature, road, h.T);
            attachments.Add(attachment);
            return new End(attachment.Endpoint, h.At, Distance(p, h.At), road.Feature);
        }

        // Ticket #92: each ground path dead end (not joined to a road, not kept free) whose outline reaches
        // another ground path's outline is moved onto that path: onto its end when that is close, else
        // onto a new node splitting it. A piece moved or split here is not moved or split again.
        private static List<(RoadSubmission Piece, long Way, PathClass Class)> JoinDeadEnds(List<(RoadSubmission Piece, long Way, PathClass Class)> kept, Func<long, double> halfOf,
            Func<long, double> minimumOf, Func<long, bool> graded, Func<string, bool> keepFree, Func<RoadSubmission, long, string?> onRoad, Action<long, string> note, out int joined)
        {
            joined = 0;
            const double Cell = 32d;
            var arms = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            var cells = new Dictionary<(int, int), List<int>>();
            int CellOf(double v) => (int)Math.Floor(v / Cell);
            var samples = new RoadPoint[kept.Count][];
            for (int i = 0; i < kept.Count; i++)
            {
                if (graded(kept[i].Way)) continue;
                RoadSubmission s = kept[i].Piece;
                foreach (string id in new[] { s.StartEndpoint, s.EndEndpoint })
                {
                    if (!arms.TryGetValue(id, out List<int>? l)) arms[id] = l = new List<int>();
                    l.Add(i);
                }
                int n = Math.Max(2, (int)Math.Ceiling(RoadsFinish.LengthOf(s)));
                samples[i] = Enumerable.Range(0, n + 1).Select(k => RoadsFinish.PointAt(s, k / (double)n)).ToArray();
                var seen = new HashSet<(int, int)>();
                foreach (RoadPoint p in samples[i])
                    if (seen.Add((CellOf(p.X), CellOf(p.Z))))
                    {
                        if (!cells.TryGetValue((CellOf(p.X), CellOf(p.Z)), out List<int>? l)) cells[(CellOf(p.X), CellOf(p.Z))] = l = new List<int>();
                        l.Add(i);
                    }
            }

            var shortAt = new HashSet<string>(Enumerable.Range(0, kept.Count).Where(i => samples[i] != null && RoadsFinish.LengthOf(kept[i].Piece) < minimumOf(kept[i].Way))
                .SelectMany(i => new[] { kept[i].Piece.StartEndpoint, kept[i].Piece.EndEndpoint }), StringComparer.Ordinal);
            var fixedPieces = new HashSet<int>();
            var moves = new Dictionary<int, List<(bool AtStart, string Id, RoadPoint At)>>();
            var splits = new Dictionary<int, List<(double T, string Id, RoadPoint At)>>();
            var movedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, List<int>> node in arms.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                if (node.Value.Count != 1 || keepFree(node.Key)) continue;
                int own = node.Value[0];
                if (fixedPieces.Contains(own)) continue;
                RoadSubmission s = kept[own].Piece;
                bool atStart = s.StartEndpoint == node.Key;
                RoadPoint p = atStart ? s.Start : s.End;
                string other = atStart ? s.EndEndpoint : s.StartEndpoint;
                double half = halfOf(kept[own].Way);
                int best = -1; double bestGap = double.MaxValue; int bestK = 0;
                var looked = new HashSet<int>();
                for (int x = CellOf(p.X) - 1; x <= CellOf(p.X) + 1; x++)
                    for (int z = CellOf(p.Z) - 1; z <= CellOf(p.Z) + 1; z++)
                    {
                        if (!cells.TryGetValue((x, z), out List<int>? l)) continue;
                        foreach (int j in l)
                        {
                            if (j == own || !looked.Add(j) || moves.ContainsKey(j) || RoadsFinish.LengthOf(kept[j].Piece) < minimumOf(kept[j].Way)) continue;
                            RoadSubmission q = kept[j].Piece;
                            if (q.StartEndpoint == other || q.EndEndpoint == other || q.StartEndpoint == node.Key || q.EndEndpoint == node.Key) continue;
                            // A path this one runs on from end to end (a line drawn twice, as tiles stitch them) is not a path it reaches.
                            RoadPoint far = atStart ? s.End : s.Start, middle = samples[own][samples[own].Length / 2];
                            double along = half + halfOf(kept[j].Way) + PathClashes.ReachMetres;
                            if (Distance(p, far) > 2 * along && samples[j].Any(v => Distance(v, far) < along) && samples[j].Any(v => Distance(v, middle) < along)) continue;
                            for (int k = 0; k < samples[j].Length; k++)
                            {
                                double gap = Distance(p, samples[j][k]) - halfOf(kept[j].Way) - half;
                                if (gap < bestGap) { bestGap = gap; best = j; bestK = k; }
                            }
                        }
                    }
                if (best < 0 || bestGap > PathClashes.ReachMetres) continue;
                RoadSubmission target = kept[best].Piece;
                double t = bestK / (double)(samples[best].Length - 1);
                RoadPoint at = samples[best][bestK];
                // A new junction closer than the game's shortest path to another is not made: the end is used.
                double snap = Math.Max(Math.Max(JoinMetres, half + halfOf(kept[best].Way)), minimumOf(kept[best].Way));
                string id; RoadPoint to;
                bool nearStart = Distance(at, target.Start) <= snap && Distance(at, target.Start) <= Distance(at, target.End), nearEnd = !nearStart && Distance(at, target.End) <= snap;
                // Nor is one made at a junction a piece shorter than that leaves: the two could not be made one.
                if (nearStart) { if (movedIds.Contains(target.StartEndpoint) || shortAt.Contains(target.StartEndpoint)) continue; id = target.StartEndpoint; to = target.Start; }
                else if (nearEnd) { if (movedIds.Contains(target.EndEndpoint) || shortAt.Contains(target.EndEndpoint)) continue; id = target.EndEndpoint; to = target.End; }
                else
                {
                    if (!splits.TryGetValue(best, out var list)) splits[best] = list = new List<(double, string, RoadPoint)>();
                    var near = list.Where(c => Distance(c.At, at) <= snap).ToList();
                    if (near.Count > 0) { id = near[0].Id; to = near[0].At; }
                    else
                    {
                        id = target.PieceId + ":path-join:" + t.ToString("0.0000", CultureInfo.InvariantCulture);
                        to = at;
                        list.Add((t, id, at));
                    }
                }
                if (id == other) continue;
                fixedPieces.Add(best);
                if (!moves.TryGetValue(own, out var m)) moves[own] = m = new List<(bool, string, RoadPoint)>();
                m.Add((atStart, id, to));
                movedIds.Add(node.Key);
                note(kept[own].Way, "a dead end was moved " + Distance(p, to).ToString("0", CultureInfo.InvariantCulture) + " m onto " + target.Feature + ", the path it reached (joined to the path it reached)");
                joined++;
            }
            if (joined == 0) return kept;

            var result = new List<(RoadSubmission Piece, long Way, PathClass Class)>(kept.Count + splits.Count);
            for (int i = 0; i < kept.Count; i++)
            {
                RoadSubmission q = kept[i].Piece;
                if (moves.TryGetValue(i, out var m))
                {
                    RoadPoint Shift(RoadPoint v, RoadPoint from, RoadPoint to) => new RoadPoint(v.X + to.X - from.X, v.Z + to.Z - from.Z);
                    var s = m.FirstOrDefault(x => x.AtStart); var e = m.FirstOrDefault(x => !x.AtStart);
                    bool ms = m.Any(x => x.AtStart), me = m.Any(x => !x.AtStart);
                    q = new RoadSubmission(q.Feature, q.SourceId, q.PieceId, q.PrefabId, ms ? s.Id : q.StartEndpoint, me ? e.Id : q.EndEndpoint,
                        ms ? s.At : q.Start, ms ? Shift(q.Control1, q.Start, s.At) : q.Control1, me ? Shift(q.Control2, q.End, e.At) : q.Control2, me ? e.At : q.End, q.Name);
                    if (q.StartEndpoint == q.EndEndpoint || RoadsFinish.LengthOf(q) < 0.5)
                    {
                        note(kept[i].Way, "LEFT:a dead-end piece whose ends both reached the same path point");
                        continue;
                    }
                }
                if (splits.TryGetValue(i, out var cuts))
                {
                    double t0 = 0; string from = q.StartEndpoint;
                    foreach (var c in cuts.OrderBy(c => c.T))
                    {
                        Part(RoadsFinish.Segment(q, t0, c.T, from, c.Id));
                        t0 = c.T; from = c.Id;
                    }
                    Part(RoadsFinish.Segment(q, t0, 1d, from, q.EndEndpoint));
                    continue;
                    // A part between two new junctions may lie on a road's outline for most of its length.
                    void Part(RoadSubmission part)
                    {
                        string? why = onRoad(part, kept[i].Way);
                        if (why != null) note(kept[i].Way, "LEFT:" + why);
                        else result.Add((part, kept[i].Way, kept[i].Class));
                    }
                }
                result.Add((q, kept[i].Way, kept[i].Class));
            }
            return result;
        }

        private readonly struct Zone
        {
            public Zone(RoadPoint centre, double radius, string name) { Centre = centre; Radius = radius; Name = name; }
            public RoadPoint Centre { get; }
            public double Radius { get; }
            public string Name { get; }
        }

        private static int ZoneOf(Zone[] zones, RoadPoint p)
        {
            for (int i = 0; i < zones.Length; i++) if (Distance(p, zones[i].Centre) < zones[i].Radius) return i;
            return -1;
        }

        private sealed class Sampled
        {
            public int All, Samples, Inside, Alongside, Overlap, Ring, OnRingRoad;
            public bool Wet;
            public string Road = "a road", AlongsideRoad = "a road", OverlapRoad = "a road", Roundabout = string.Empty;
        }

        // Samples along a piece: how many lie inside a road's outline or beside a road with sidewalks
        // (away from the piece's own joins), how many inside a collapsed roundabout, and whether any is on water.
        private static Sampled Along(RoadSubmission s, double half, RoadIndex index, bool[] withSidewalks, Zone[] zones, WaterPlan? water, HashSet<string> joined)
        {
            var result = new Sampled();
            double length = RoadsFinish.LengthOf(s);
            int n = Math.Max(2, (int)Math.Ceiling(length / SampleMetres));
            var roads = new Dictionary<int, int>();
            var beside = new Dictionary<int, int>();
            var rings = new Dictionary<int, int>();
            var overlaps = new Dictionary<int, int>();
            double cosAlong = Math.Cos(AlongDegrees * Math.PI / 180d);
            // Near a join the path crosses the road's outline to reach its centre line: as far as that road's half width.
            double ClearOf(RoadPoint end) { RoadIndex.Hit? h = index.Nearest(end, JoinMetres); return h == null ? 0 : index.HalfWidths[h.Value.Road] + KerbMetres; }
            double clearStart = joined.Contains(s.StartEndpoint) ? ClearOf(s.Start) : 0, clearEnd = joined.Contains(s.EndEndpoint) ? ClearOf(s.End) : 0;
            for (int i = 0; i <= n; i++)
            {
                double t = i / (double)n;
                RoadPoint p = RoadsFinish.PointAt(s, t);
                if (water != null && water.IsWaterAt(p.X, p.Z)) result.Wet = true;
                result.All++;
                int zone = ZoneOf(zones, p);
                if (zone >= 0)
                {
                    result.Ring++;
                    rings[zone] = (rings.TryGetValue(zone, out int z) ? z : 0) + 1;
                    if (Distance(p, zones[zone].Centre) < zones[zone].Radius - RoundaboutMarginMetres + half) result.OnRingRoad++;
                }
                if (Distance(p, s.Start) < clearStart || Distance(p, s.End) < clearEnd) continue;
                result.Samples++;
                int overlap = index.Covering(p, half - PathClashes.ToleranceMetres, groundOnly: true);
                if (overlap >= 0)
                {
                    result.Overlap++;
                    overlaps[overlap] = (overlaps.TryGetValue(overlap, out int o) ? o : 0) + 1;
                }
                int covering = index.Covering(p, half / 2d);
                if (covering >= 0)
                {
                    result.Inside++;
                    roads[covering] = (roads.TryGetValue(covering, out int c) ? c : 0) + 1;
                    continue;
                }
                RoadPoint a = RoadsFinish.PointAt(s, Math.Max(0, t - 0.02)), b = RoadsFinish.PointAt(s, Math.Min(1, t + 0.02));
                int along = index.Beside(p, b.X - a.X, b.Z - a.Z, SidewalkGapMetres, cosAlong, withSidewalks);
                if (along >= 0)
                {
                    result.Alongside++;
                    beside[along] = (beside.TryGetValue(along, out int c) ? c : 0) + 1;
                }
            }
            if (roads.Count > 0) result.Road = index.Roads[roads.OrderByDescending(r => r.Value).First().Key].Feature;
            if (beside.Count > 0) result.AlongsideRoad = index.Roads[beside.OrderByDescending(r => r.Value).First().Key].Feature;
            if (overlaps.Count > 0) result.OverlapRoad = index.Roads[overlaps.OrderByDescending(r => r.Value).First().Key].Feature;
            if (rings.Count > 0) result.Roundabout = zones[rings.OrderByDescending(r => r.Value).First().Key].Name;
            return result;
        }

        private static List<(string S, string E, RoadPoint A, RoadPoint B, RoadPoint C, RoadPoint D)> Halves((string S, string E, RoadPoint A, RoadPoint B, RoadPoint C, RoadPoint D) c, string middleId)
        {
            RoadPoint Mid(RoadPoint p, RoadPoint q) => new RoadPoint((p.X + q.X) * 0.5, (p.Z + q.Z) * 0.5);
            RoadPoint ab = Mid(c.A, c.B), bc = Mid(c.B, c.C), cd = Mid(c.C, c.D);
            RoadPoint abc = Mid(ab, bc), bcd = Mid(bc, cd), m = Mid(abc, bcd);
            return new List<(string, string, RoadPoint, RoadPoint, RoadPoint, RoadPoint)> { (c.S, middleId, c.A, ab, abc, m), (middleId, c.E, m, bcd, cd, c.D) };
        }

        internal static (CanonicalTransportGraph Graph, TransportGraphEdge[] Edges) CompileMappedPaths(
            TransportDataset dataset, IReadOnlyList<TransportWay> roads, ImportRequest request, MapCoordinateContext context)
        {
            var roadIds = new HashSet<long>(roads.Select(w => w.OsmWayId));
            (bool? footOnCycleway, _) = PathAccessDefaults.At(request.Centre.LatitudeDegrees, request.Centre.LongitudeDegrees);
            TransportWay[] paths = SelectMappedPaths(dataset, request.DetailLevel, roadIds, footOnCycleway, (_, _) => { })
                .Select(p => p.Way).Where(w => !roadIds.Contains(w.OsmWayId)).ToArray();
            var pathIds = new HashSet<long>(paths.Select(w => w.OsmWayId));
            CanonicalTransportGraph graph = new TransportTopologyCompiler().Compile(
                AtGroundLevel(dataset, paths.Concat(roads).ToArray(), out _), context);
            return (graph, graph.Edges.Where(e => pathIds.Contains(e.SourceWayId)).ToArray());
        }

        // The street and sidewalk network determines which unnamed footways and steps link streets.
        private static List<(TransportWay Way, PathClass Class)> SelectMappedPaths(TransportDataset dataset, DetailLevel detailLevel,
            HashSet<long> streetWayIds, bool? footOnCycleway, Action<string, string> LeaveOut)
        {
            var contactsByNode = new Dictionary<long, List<long>>();
            foreach (TransportWay w in dataset.Ways)
            {
                bool street = streetWayIds.Contains(w.OsmWayId);
                if (!street && !(PathHighways.Contains(w.Semantics.Highway) && Excluded(w, out _) is string why && (why.StartsWith("Sidewalks", StringComparison.Ordinal) || why.StartsWith("Crossings", StringComparison.Ordinal)))) continue;
                foreach (long n in w.OrderedNodeIds)
                {
                    if (!contactsByNode.TryGetValue(n, out List<long>? l)) contactsByNode[n] = l = new List<long>();
                    if (!l.Contains(w.OsmWayId)) l.Add(w.OsmWayId);
                }
            }

            // Selection by class and Detail level.
            (HashSet<long> mainCycle, HashSet<long> routed) = Routes(dataset);
            string NotAt(DetailLevel lowest) => "not included at Detail level " + RoadSelection.DisplayName(detailLevel) + "; included from " + RoadSelection.DisplayName(lowest);
            var included = new List<(TransportWay Way, PathClass Class)>();
            // Unnamed footways at Streets: kept when they link streets (greenbelt and park paths), decided below.
            var unnamed = new List<(TransportWay Way, PathClass Class)>();
            foreach (TransportWay way in dataset.Ways)
            {
                if (!PathHighways.Contains(way.Semantics.Highway)) continue;
                string? excluded = Excluded(way, out string reason);
                if (excluded != null) { LeaveOut(excluded, reason); continue; }
                PathClass cls = Classify(way, footOnCycleway);
                bool isPrivate = IsPrivate(way);
                bool named = way.Semantics.Name.Length != 0 || routed.Contains(way.OsmWayId);
                DetailLevel lowest = isPrivate ? DetailLevel.Everything
                    : cls == PathClass.Cycle || cls == PathClass.Shared ? (mainCycle.Contains(way.OsmWayId) ? DetailLevel.MainRoads : DetailLevel.Streets)
                    : cls == PathClass.PedestrianStreet || named ? DetailLevel.Streets : DetailLevel.Everything;
                if (lowest <= detailLevel) { included.Add((way, cls)); continue; }
                if (!isPrivate && detailLevel == DetailLevel.Streets && (cls == PathClass.Foot || cls == PathClass.Steps) && Tag(way, "footway") != "access_aisle")
                {
                    unnamed.Add((way, cls));
                    continue;
                }
                string summary = isPrivate ? "Private paths"
                    : cls == PathClass.Cycle || cls == PathClass.Shared ? "Cycle and shared paths off the main cycle routes"
                    : cls == PathClass.PedestrianStreet ? "Pedestrian streets"
                    : "Footpaths and steps without a name";
                LeaveOut(summary, NotAt(lowest));
            }
            if (unnamed.Count > 0)
            {
                // Groups of paths joined at shared nodes; an unnamed footway is kept when its group
                // touches two or more different streets (or their sidewalk and crossing lines).
                var parent = new Dictionary<long, long>();
                long Find(long x) { while (parent.TryGetValue(x, out long p) && p != x) { long gp = parent.TryGetValue(p, out long g) ? g : p; parent[x] = gp; x = gp; } return x; }
                var all = included.Concat(unnamed).ToArray();
                var firstWayAt = new Dictionary<long, long>();
                foreach (var (way, _) in all)
                {
                    if (!parent.ContainsKey(way.OsmWayId)) parent[way.OsmWayId] = way.OsmWayId;
                    foreach (long n in way.OrderedNodeIds)
                    {
                        if (!firstWayAt.TryGetValue(n, out long other)) { firstWayAt[n] = way.OsmWayId; continue; }
                        long a = Find(way.OsmWayId), b = Find(other);
                        if (a != b) parent[a] = b;
                    }
                }
                var touched = new Dictionary<long, HashSet<long>>();
                foreach (var (way, _) in all)
                {
                    long root = Find(way.OsmWayId);
                    if (!touched.TryGetValue(root, out HashSet<long>? set)) touched[root] = set = new HashSet<long>();
                    foreach (long n in way.OrderedNodeIds)
                        if (contactsByNode.TryGetValue(n, out List<long>? ways)) foreach (long c in ways) set.Add(c);
                }
                foreach (var (way, cls) in unnamed)
                {
                    if (touched[Find(way.OsmWayId)].Count >= 2) included.Add((way, cls));
                    else LeaveOut("Footpaths and steps without a name that link no streets", NotAt(DetailLevel.Everything));
                }
            }

            return included;
        }

        // The path ways and the roads' ways with their nodes, without node tags and grade tags: junctions come from shared nodes only.
        private static TransportDataset AtGroundLevel(TransportDataset dataset, IReadOnlyList<TransportWay> ways, out long[] collapsed)
        {
            var nodeIds = new HashSet<long>(ways.SelectMany(w => w.OrderedNodeIds));
            (TransportNode[] nodes, TransportWay[] merged, long[] lost) = RoadsCleanup.MergeCoincidentNodes(
                dataset.Nodes.Where(n => nodeIds.Contains(n.OsmNodeId)).Select(n => new TransportNode(n.OsmNodeId, n.Coordinate)),
                ways.Select(w => new TransportWay(w.OsmWayId, w.OrderedNodeIds, w.Tags.Where(t => !GradeTags.Contains(t.Key)))));
            collapsed = lost;
            IEnumerable<TransportSourceDisposition> represented =
                nodes.Select(n => new TransportSourceDisposition(TransportSourceElementType.Node, n.OsmNodeId, TransportSourceDispositionKind.Represented, "path-node"))
                .Concat(merged.Select(w => new TransportSourceDisposition(TransportSourceElementType.Way, w.OsmWayId, TransportSourceDispositionKind.Represented, "path")));
            return new TransportDataset(nodes, merged, Array.Empty<TransportRelation>(), represented);
        }

        private static IEnumerable<long> WayIds(IEnumerable<RoadSubmission> pieces)
        {
            foreach (RoadSubmission s in pieces)
            {
                // Roads from map tiles share the tiles' ids with their path ways; tracks from tiles have ids of their own.
                string? prefix = s.SourceId.StartsWith("osm:way:", StringComparison.Ordinal) ? "osm:way:" : s.SourceId.StartsWith("tiles:road:", StringComparison.Ordinal) ? "tiles:road:" : null;
                if (prefix != null && long.TryParse(s.SourceId.Substring(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out long id)) yield return id;
            }
        }

        private static string Tag(TransportWay way, string key)
        {
            foreach (TransportTag t in way.Tags) if (t.Key == key) return t.Value;
            return string.Empty;
        }

        internal static string FeatureName(TransportWay way)
        {
            string name = way.Semantics.Name.Length != 0 ? way.Semantics.Name : way.Semantics.Reference;
            return "path " + RoadsLayer.SourceId(way) + (name.Length != 0 ? " " + name : string.Empty) + " (" + way.Semantics.Highway + ")";
        }

        private static RoadPoint Cs2(MapCoordinateContext context, LocalCoordinate local)
        {
            Cs2HorizontalCoordinate p = context.LocalToCS2(local);
            return new RoadPoint(p.X, p.Z);
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        /// <summary>The planned road pieces as short straight segments in a grid, for nearest-road queries.</summary>
        private sealed class RoadIndex
        {
            private const double Cell = 32d;
            private readonly List<(int Road, double T0, double T1, RoadPoint A, RoadPoint B)> _segments = new List<(int, double, double, RoadPoint, RoadPoint)>();
            private readonly Dictionary<(int, int), List<int>> _grid = new Dictionary<(int, int), List<int>>();

            private readonly IReadOnlyDictionary<RoadSubmission, RoadSubmission>? _beforeSpread;

            public RoadIndex(IReadOnlyList<RoadSubmission> roads, Func<RoadSubmission, double> halfWidth,
                IReadOnlyDictionary<RoadSubmission, RoadSubmission>? beforeSpread = null)
            {
                _beforeSpread = beforeSpread;
                Roads = roads;
                HalfWidths = roads.Select(halfWidth).ToArray();
                MaxHalfWidth = HalfWidths.Length == 0 ? 0 : HalfWidths.Max();
                for (int r = 0; r < roads.Count; r++)
                {
                    RoadSubmission s = roads[r];
                    int n = Math.Max(4, (int)Math.Ceiling(RoadsFinish.LengthOf(s) / SampleMetres));
                    RoadPoint previous = s.Start;
                    for (int i = 1; i <= n; i++)
                    {
                        RoadPoint p = i == n ? s.End : RoadsFinish.PointAt(s, i / (double)n);
                        int k = _segments.Count;
                        _segments.Add((r, (i - 1) / (double)n, i / (double)n, previous, p));
                        for (int x = CellOf(Math.Min(previous.X, p.X)); x <= CellOf(Math.Max(previous.X, p.X)); x++)
                            for (int z = CellOf(Math.Min(previous.Z, p.Z)); z <= CellOf(Math.Max(previous.Z, p.Z)); z++)
                            {
                                if (!_grid.TryGetValue((x, z), out List<int>? list)) _grid[(x, z)] = list = new List<int>();
                                list.Add(k);
                            }
                        previous = p;
                    }
                }
            }

            public IReadOnlyList<RoadSubmission> Roads { get; }
            public double[] HalfWidths { get; }
            public double MaxHalfWidth { get; }

            public readonly struct Hit
            {
                public Hit(int road, double t, RoadPoint at, double distance) { Road = road; T = t; At = at; Distance = distance; }
                public int Road { get; }
                public double T { get; }
                public RoadPoint At { get; }
                public double Distance { get; }
            }

            /// <summary>The closest point on any road piece within <paramref name="radius"/>, or null.</summary>
            public Hit? Nearest(RoadPoint p, double radius, Func<int, bool>? eligible = null)
            {
                Hit? best = null;
                var seen = new HashSet<int>();
                for (int x = CellOf(p.X - radius); x <= CellOf(p.X + radius); x++)
                    for (int z = CellOf(p.Z - radius); z <= CellOf(p.Z + radius); z++)
                    {
                        if (!_grid.TryGetValue((x, z), out List<int>? list)) continue;
                        foreach (int k in list)
                        {
                            if (!seen.Add(k)) continue;
                            var s = _segments[k];
                            if (eligible != null && !eligible(s.Road)) continue;
                            double dx = s.B.X - s.A.X, dz = s.B.Z - s.A.Z, l2 = dx * dx + dz * dz;
                            double f = l2 > 0 ? Math.Max(0, Math.Min(1, ((p.X - s.A.X) * dx + (p.Z - s.A.Z) * dz) / l2)) : 0;
                            var q = new RoadPoint(s.A.X + dx * f, s.A.Z + dz * f);
                            double d = Distance(p, q);
                            if (d <= radius && (best == null || d < best.Value.Distance)) best = new Hit(s.Road, s.T0 + (s.T1 - s.T0) * f, q, d);
                        }
                    }
                if (best == null) return null;
                // On the curve itself, so the Mod finds the built road where the path ends.
                RoadPoint on = RoadsFinish.PointAt(Roads[best.Value.Road], best.Value.T);
                return new Hit(best.Value.Road, best.Value.T, on, Distance(p, on));
            }

            /// <summary>A road piece whose outline, widened by <paramref name="margin"/>, covers the point, or -1.</summary>
            public int Covering(RoadPoint p, double margin, bool groundOnly = false)
            {
                double radius = MaxHalfWidth + margin;
                for (int x = CellOf(p.X - radius); x <= CellOf(p.X + radius); x++)
                    for (int z = CellOf(p.Z - radius); z <= CellOf(p.Z + radius); z++)
                    {
                        if (!_grid.TryGetValue((x, z), out List<int>? list)) continue;
                        foreach (int k in list)
                        {
                            var s = _segments[k];
                            if (groundOnly && Roads[s.Road].Level != 0) continue;
                            double dx = s.B.X - s.A.X, dz = s.B.Z - s.A.Z, l2 = dx * dx + dz * dz;
                            double f = l2 > 0 ? Math.Max(0, Math.Min(1, ((p.X - s.A.X) * dx + (p.Z - s.A.Z) * dz) / l2)) : 0;
                            if (Distance(p, new RoadPoint(s.A.X + dx * f, s.A.Z + dz * f)) < HalfWidths[s.Road] + margin) return s.Road;
                        }
                    }
                return -1;
            }

            /// <summary>
            /// A road piece, among those <paramref name="eligible"/>, whose edge is within
            /// <paramref name="gap"/> of the point and which runs in the direction (dx, dz) either
            /// way to within the angle whose cosine is <paramref name="cosAlong"/>; or -1.
            /// </summary>
            public int Beside(RoadPoint p, double dx, double dz, double gap, double cosAlong, bool[] eligible)
            {
                double dl = Math.Sqrt(dx * dx + dz * dz);
                if (dl <= 0) return -1;
                double radius = MaxHalfWidth + gap;
                for (int x = CellOf(p.X - radius); x <= CellOf(p.X + radius); x++)
                    for (int z = CellOf(p.Z - radius); z <= CellOf(p.Z + radius); z++)
                    {
                        if (!_grid.TryGetValue((x, z), out List<int>? list)) continue;
                        foreach (int k in list)
                        {
                            var s = _segments[k];
                            if (!eligible[s.Road]) continue;
                            double reach = HalfWidths[s.Road] + gap;
                            if (!Parallel(s.A, s.B, reach)) continue;
                            // A final bend or sideways shift cannot turn an independent
                            // path into a sidewalk. Confirm against the earlier course.
                            if (_beforeSpread == null || !_beforeSpread.TryGetValue(Roads[s.Road], out var before)
                                || WasBeside(before, reach)) return s.Road;
                        }
                    }
                return -1;

                bool WasBeside(RoadSubmission road, double reach)
                {
                    int n = Math.Max(4, (int)Math.Ceiling(RoadsFinish.LengthOf(road) / SampleMetres));
                    RoadPoint a = road.Start;
                    for (int i = 1; i <= n; i++)
                    {
                        RoadPoint b = RoadsFinish.PointAt(road, i / (double)n);
                        if (Parallel(a, b, reach)) return true;
                        a = b;
                    }
                    return false;
                }

                bool Parallel(RoadPoint a, RoadPoint b, double reach)
                {
                    double sx = b.X - a.X, sz = b.Z - a.Z, l2 = sx * sx + sz * sz;
                    if (l2 <= 0) return false;
                    double f = Math.Max(0, Math.Min(1, ((p.X - a.X) * sx + (p.Z - a.Z) * sz) / l2));
                    return Distance(p, new RoadPoint(a.X + sx * f, a.Z + sz * f)) <= reach
                        && Math.Abs(sx * dx + sz * dz) / (Math.Sqrt(l2) * dl) >= cosAlong;
                }
            }

            private static int CellOf(double v) => (int)Math.Floor(v / Cell);
        }
    }
}
