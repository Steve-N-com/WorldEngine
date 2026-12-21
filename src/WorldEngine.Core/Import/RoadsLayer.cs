using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Providers.OSM;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Transport.Geometry;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Plans the Roads Layer in one pass: select OpenStreetMap roads by Detail level, split them at
    /// junctions, simplify surface street blocks, and fit game courses in submission order.
    /// </summary>
    internal static class RoadsLayer
    {
        // Downloads are cached per place for good: a second Import of the same place is offline.
        private const string CacheEpoch = "worldengine-roads/1";
        private const string Feature = "Roads";
        private const string StreetLaneReason = "lanes from the rest of the street";
        // Tags that put a road above or below ground. Bridges and tunnels are remembered by level
        // before the topology is compiled; on the ways compiled these tags carry nothing more and are
        // dropped so they cannot split a road (bridge=no, layer=0, covered, location).
        private static readonly HashSet<string> GradeTags = new HashSet<string>(StringComparer.Ordinal) { "bridge", "tunnel", "layer", "level", "covered", "location" };

        /// <param name="ground">The water and terrain plans; awaited only before the bridges and tunnels (ticket #89).</param>
        public static async Task<RoadsPlan?> PlanAsync(ImportRequest request, MapCoordinateContext context, ISourceData source, IProgress<string>? progress, List<ReportEntry> report, CancellationToken token,
            Task<(WaterPlan?, TerrainPlan?)> ground, Action<AcquiredRoads>? acquiredHook = null, Task<AcquiredRoads>? acquisition = null)
        {
            WaterPlan? water = null;
            TerrainPlan? terrain = null;
            TerrainPlan? beforeRoads = null;
            RoadCatalogue? catalogue = request.RoadCatalogue;
            if (catalogue == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "the game's road catalogue was not available, so no road type could be chosen"));
                return null;
            }

            // OpenStreetMap first, the map tiles when it does not answer (RoadSources).
            AcquiredRoads acquired = await (acquisition ?? Acquire(request, context, source, progress, token)).ConfigureAwait(false);
            // The same download carries the railways (Rail Layer): read once.
            acquiredHook?.Invoke(acquired);
            if (acquired.Dataset == null)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, acquired.Failure));
                return null;
            }
            TransportDataset dataset = acquired.Dataset;
            int firstEntry = report.Count;

            progress?.Report("Roads: splitting roads at junctions");
            RoadSelection selection = RoadSelection.Select(dataset, request.DetailLevel, request.RoadClasses);
            IReadOnlyList<TransportWay> selected = selection.Included;
            var streetLanes = FillStreetLanes(selected);
            int? InferredLanes(TransportWay way) => streetLanes.TryGetValue(way.OsmWayId, out int? count) ? count : null;
            // Bridges and roads on a positive layer (level above 0), tunnels and roads below ground
            // (below 0), by source id: their level orders stacked crossings.
            var levels = new Dictionary<string, int>(StringComparer.Ordinal);
            var explicitTunnels = new HashSet<string>(StringComparer.Ordinal);
            foreach (TransportWay way in selected)
            {
                int? level = GradeLevel(way);
                if (level.HasValue) levels[SourceId(way)] = level.Value;
                if (level < 0 && string.Equals(way.Semantics.Tunnel, "yes", StringComparison.OrdinalIgnoreCase))
                    explicitTunnels.Add(SourceId(way));
            }

            // Rings for which no game roundabout fits the roads as planned are planned again as rings.
            TransportDataset mapped = dataset;
            IReadOnlyList<TransportWay> mappedSelected = selected;
            IReadOnlyDictionary<string, string>? keep = null;
            int beforeRings = report.Count;
            RoadsPlan plan;
            // What DoubledRoads and LostJoins did before the plan was finished, for the Layer's note.
            string doubledNote = string.Empty;
            // Ticket-122: the channels that give way to the roads beside them, narrowed once the last pass is planned.
            ChannelGiveWay? giveWay = null;
            Func<string, bool>? preserveApproach = null;
            Func<RoadSubmission, bool> keepJoinSemantics = _ => false;
            IReadOnlyList<(HighwayMerge Merge, string Reason, bool Grade)>? previousMerges = null;
            for (int pass = 0; ; pass++)
            {
                dataset = mapped;
                selected = mappedSelected;
                // Small roundabout rings become one junction for the game's roundabout object (Roundabouts Layer).
                // Roads from tiles carry the rings found by their shape (VectorTileRoads.MarkRings, issue #71).
                IReadOnlyList<RoundaboutSource> roundabouts = Array.Empty<RoundaboutSource>();
                if (request.Includes(Layer.Roundabouts))
                {
                    RoundaboutCollapse.Result rings;
                    using (PlanTiming.Time(Feature, "roundabout rings, pass " + (pass + 1)))
                    rings = RoundaboutCollapse.Run(dataset, selected, context, request.MapSizeMetres,
                        way => TypeOf(catalogue, way, InferredLanes(way))?.Best.WidthMeters, way => levels.ContainsKey(SourceId(way)), SourceId, FeatureName, keep);
                    dataset = rings.Dataset;
                    selected = rings.Selected;
                    roundabouts = rings.Sources;
                    report.AddRange(rings.RoadEntries);
                }

                CanonicalTransportGraph graph;
                long[] collapsed;
                try
                {
                    using (PlanTiming.Time(Feature, "junctions, pass " + (pass + 1)))
                    graph = new TransportTopologyCompiler().Compile(AtGroundLevel(dataset, selected, out collapsed), context);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    report.Add(new ReportEntry(Outcome.Skipped, Feature, "the road network could not be prepared: " + ex.Message));
                    return null;
                }
                token.ThrowIfCancellationRequested();

                progress?.Report("Roads: choosing road types for " + graph.Edges.Count.ToString("N0", CultureInfo.InvariantCulture) + " pieces");
                Dictionary<long, TransportWay> ways = selected.ToDictionary(w => w.OsmWayId);
                var planned = new List<PlannedRoad>();
                var byWay = graph.Edges.ToLookup(e => e.SourceWayId);
                var nodeDegrees = graph.Report.NodeDegrees.ToDictionary(node => node.NodeId, node => node.Degree, StringComparer.Ordinal);
                var laneFillStreets = new Dictionary<string, int?>(StringComparer.Ordinal);
                var widthsWithoutLaneFill = new Dictionary<string, double>(StringComparer.Ordinal);
                int outside = 0, cycleLanes = 0, cycleLaneTypes = 0;
                foreach (long id in collapsed)
                    report.Add(new ReportEntry(Outcome.Skipped, FeatureName(ways[id]), "all of its points lie at one position"));
                foreach (TransportGraphWayOutcome outcome in graph.Report.WayOutcomes.OrderBy(o => o.SourceWayId))
                {
                    if (!ways.TryGetValue(outcome.SourceWayId, out TransportWay? way)) continue;
                    if (outcome.Outcome == TransportGraphCompilationOutcomeKind.OutsideAreaOfInterest)
                    {
                        if (Tunnels.IsMapped(way)) report.Add(new ReportEntry(Outcome.Skipped, FeatureName(way), "the tunnel lies entirely outside the map"));
                        else outside++;
                        continue;
                    }
                    string feature = FeatureName(way);
                    if (outcome.Outcome != TransportGraphCompilationOutcomeKind.Represented)
                    {
                        report.Add(new ReportEntry(Outcome.Skipped, feature, "the road could not be read: " + outcome.Reason));
                        continue;
                    }

                    RoadClass roadClass = RoadSelection.RoadClassOf(way.Semantics.Highway);
                    bool oneWay = IsOneWay(way.Semantics, roadClass);
                    bool bike = HasCycleLane(way.Semantics);
                    int? inferred = InferredLanes(way);
                    RoadTypeChoice? choice = TypeOf(catalogue, way, roadClass, oneWay, bike, inferred, out int lanes);
                    string laneReason = inferred.HasValue ? StreetLaneReason : string.Empty;
                    if (inferred.HasValue && choice != null)
                    {
                        RoadTypeChoice? fallback = TypeOf(catalogue, way, roadClass, oneWay, bike, null, out int fallbackLanes);
                        double inferredMinimum = RoadsCleanup.ConnectedMinimumMeters(choice.Best);
                        if (fallback != null)
                        {
                            double defaultMinimum = RoadsCleanup.ConnectedMinimumMeters(fallback.Best);
                            if (defaultMinimum < inferredMinimum && byWay[way.OsmWayId].Any(edge =>
                            {
                                double length = TransportGeometryMath.PolylineLength(edge.Shape.Select(point => point.Coordinate).ToArray())
                                    * context.HorizontalScale;
                                // A narrow type gives crowded junctions more room when even the default needs lengthening.
                                int combinedArms = nodeDegrees[edge.FromNodeId] + nodeDegrees[edge.ToNodeId] - 2;
                                return length < inferredMinimum && (length >= defaultMinimum || combinedArms > RoadsCleanup.MaximumClusterArms);
                            }))
                            {
                                inferred = null;
                                choice = fallback;
                                lanes = fallbackLanes;
                                laneReason = "kept the default lanes because the inferred road type needs a longer piece between junctions";
                            }
                            else if (fallback.Best.WidthMeters < choice.Best.WidthMeters)
                                widthsWithoutLaneFill[SourceId(way)] = fallback.Best.WidthMeters;
                        }
                    }
                    if (streetLanes.ContainsKey(way.OsmWayId)) laneFillStreets[SourceId(way)] = inferred;
                    if (bike && choice != null) { cycleLanes++; if ((choice.Best.BikeLanes ?? 0) > 0) cycleLaneTypes++; }
                    if (choice == null)
                    {
                        report.Add(new ReportEntry(Outcome.Skipped, feature, "no road type in the game fits a " + (oneWay ? "one-way " : "two-way ") + way.Semantics.Highway + " road"));
                        continue;
                    }

                    report.Add(new ReportEntry(laneReason.Length == 0 ? Outcome.Built : Outcome.Approximated, feature, laneReason));
                    planned.Add(new PlannedRoad(way, roadClass, choice, feature, lanes));
                }

                report.AddRange(selection.LeftOut);
                if (outside > 0)
                    report.Add(new ReportEntry(Outcome.Skipped, "Roads outside the map",
                        outside.ToString(CultureInfo.InvariantCulture) + " roads lie entirely outside the map", outside));

                progress?.Report("Roads: fitting curves");
                var pieces = new List<(RoadSubmission, RoadTypeChoice)>();
                var sourceLines = new Dictionary<RoadSubmission, RoadPoint[]>();
                var sourceEdges = new Dictionary<RoadSubmission, (PlannedRoad Road, TransportGraphEdge Edge)>();
                var facts = planned.ToDictionary(r => SourceId(r.Way), r => new CarriagewayFacts(r.Class, r.Lanes, levels.ContainsKey(SourceId(r.Way)), IsLink(r.Way),
                    levels.TryGetValue(SourceId(r.Way), out int level) ? level : 0,
                    RoadSelection.Classify(r.Way.Semantics) == RoadSelection.WayKind.MinorService, r.Way.Semantics.Reference), StringComparer.Ordinal);
                Highways.Classify(graph, dataset, context, ways, facts);
                var reducedLanes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (PlannedRoad road in planned)
                {
                    CarriagewayFacts fact = facts[SourceId(road.Way)];
                    if (!fact.Highway || !road.Type.OneWay || road.Type.ForwardLanes >= road.Lanes) continue;
                    if (!Highways.AllowsType(fact, road.Type) && catalogue.Find(RoadClass.Motorway, RoadDirection.OneWay, road.Lanes) is { } highway
                        && highway.Best.ForwardLanes > road.Type.ForwardLanes) road.Choice = highway;
                    string laneSource = laneFillStreets.TryGetValue(SourceId(road.Way), out int? fill) && fill.HasValue ? "inferred" : "mapped";
                    reducedLanes[road.Feature] = FormattableString.Invariant($"uses {road.Type.ForwardLanes} of the {road.Lanes} {laneSource} lanes because the stock catalogue has no closer one-way type");
                }
                if (reducedLanes.Count != 0)
                    for (int i = 0; i < report.Count; i++)
                    {
                        ReportEntry e = report[i];
                        if (reducedLanes.TryGetValue(e.Feature, out string? note))
                            report[i] = new ReportEntry(Outcome.Approximated, e.Feature, e.Reason.Length == 0 ? note : e.Reason + "; " + note);
                    }
                var approaches = SurfaceStreets.GradeApproaches(graph, planned.ToDictionary(r => r.Way.OsmWayId, r => SourceId(r.Way)), facts);
                var nearRoundabout = new HashSet<string>(roundabouts.SelectMany(r => r.Roads), StringComparer.Ordinal);
                approaches.UnionWith(nearRoundabout);
                bool LegacySource(string id) => !facts.TryGetValue(id, out CarriagewayFacts? fact) || !SurfaceStreets.IsSurface(fact) || approaches.Contains(id);
                preserveApproach = LegacySource;
                // Staying on a way or taking another road does not require a U-turn back onto the same way.
                var restrictionMembers = mapped.Relations.Where(r => r.Semantics.IsRestriction)
                    .Where(r => r.Semantics.Restriction != "no_u_turn"
                        || !r.OrderedMembers.Any(m => m.Role == "from" && r.OrderedMembers.Any(n => n.Role == "to" && n.Reference == m.Reference)))
                    .SelectMany(r => r.OrderedMembers).ToArray();
                var viaNodes = new HashSet<long>(restrictionMembers.Where(m => m.MemberType == TransportRelationMemberType.Node && m.Role == "via").Select(m => m.Reference));
                var restrictedJunctions = new HashSet<string>(graph.Nodes.Where(n => n.SourceNodeId.HasValue && viaNodes.Contains(n.SourceNodeId.Value))
                    .Select(n => n.StableId), StringComparer.Ordinal);
                var viaWays = new HashSet<string>(restrictionMembers.Where(m => m.MemberType == TransportRelationMemberType.Way && m.Role == "via")
                    .Select(m => "osm:way:" + m.Reference.ToString(CultureInfo.InvariantCulture)), StringComparer.Ordinal);
                keepJoinSemantics = s => viaWays.Contains(s.SourceId) || restrictedJunctions.Contains(s.StartEndpoint)
                    || restrictedJunctions.Contains(s.EndEndpoint) || nearRoundabout.Contains(s.SourceId);
                string passName = ", pass " + (pass + 1).ToString(CultureInfo.InvariantCulture);
                // The most important classes first.
                using (PlanTiming.Time(Feature, "curves" + passName))
                    foreach (PlannedRoad road in planned.OrderBy(r => (int)r.Class).ThenBy(r => r.Way.OsmWayId))
                        foreach (TransportGraphEdge edge in byWay[road.Way.OsmWayId].OrderBy(e => e.StableId, StringComparer.Ordinal))
                        {
                            if (!SurfaceStreets.IsSurface(facts[SourceId(road.Way)]) || road.Way.Semantics.IsRoundabout || edge.Shape.Count < 2)
                            {
                                pieces.AddRange(Submit(road, edge, graph, context, road.Type).Select(s => (s, road.Choice)));
                                continue;
                            }
                            string from = edge.FromNodeId, to = edge.ToNodeId;
                            RoadPoint[] line = edge.Shape.Select(p => Cs2(context, p.Coordinate)).ToArray();
                            line[0] = Cs2(context, graph.GetNode(from).Coordinate);
                            line[line.Length - 1] = Cs2(context, graph.GetNode(to).Coordinate);
                            if (edge.Oneway == TransportOnewayDirection.Reverse)
                            {
                                (from, to) = (to, from);
                                Array.Reverse(line);
                            }
                            var sourceEdge = new RoadSubmission(road.Feature, SourceId(road.Way), edge.StableId, road.Type.PrefabId,
                                from, to, line[0], line[1], line[line.Length - 2], line[line.Length - 1], RoadNamesReport.StreetName(road.Way));
                            sourceLines.Add(sourceEdge, line);
                            sourceEdges.Add(sourceEdge, (road, edge));
                            pieces.Add((sourceEdge, road.Choice));
                        }
                var originalHighwayPieces = new HashSet<(string, string)>(pieces.Where(p => facts[p.Item1.SourceId].Highway)
                    .Select(p => (p.Item1.SourceId, p.Item1.PieceId)));
                int surfaceMerged, surfaceLeft;
                IReadOnlyDictionary<string, RoadPoint[]> surfaceOrigins;
                HashSet<string> keepCarriageways;
                var streetSemantics = planned.ToDictionary(r => SourceId(r.Way), r => r.Way.Semantics, StringComparer.Ordinal);
                using (PlanTiming.Time(Feature, "surface street blocks" + passName))
                    (pieces, surfaceMerged, surfaceLeft, surfaceOrigins, keepCarriageways) = SurfaceStreets.Plan(pieces, sourceLines, facts, streetSemantics, laneFillStreets, catalogue, report, LegacySource,
                        (guide, type, reverse) => Submit(sourceEdges[guide].Road, sourceEdges[guide].Edge, graph, context, type, reverse), restrictedJunctions, viaWays);

                var controlSources = acquired.Source == RoadSource.OpenStreetMap
                    ? TrafficControlSource.Read(dataset, selected, context, SourceId) : Array.Empty<TrafficControlSource>();
                var choiceOf = planned.ToDictionary(r => SourceId(r.Way), r => r.Choice, StringComparer.Ordinal);
                var tramVariantOf = catalogue.Types.Where(t => t.TramVariantOf != null)
                    .ToDictionary(t => t.PrefabId, t => t.TramVariantOf!, StringComparer.Ordinal);
                var secondaryLinks = new HashSet<string>(planned.Where(r => r.Way.Semantics.Highway == "secondary_link").Select(r => SourceId(r.Way)), StringComparer.Ordinal);
                var interchangeLinks = new HashSet<string>(selected.Where(IsLink).Select(SourceId), StringComparer.Ordinal);
                var widths = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First().WidthMeters, StringComparer.Ordinal);
                var rampWays = planned.Where(r => facts[SourceId(r.Way)].Highway && IsLink(r.Way)).ToDictionary(r => SourceId(r.Way), r => r.Way, StringComparer.Ordinal);
                RoadPoint[] RampCourse(RoadSubmission s) => !rampWays.TryGetValue(s.SourceId, out var way) ? Array.Empty<RoadPoint>()
                    : way.OrderedNodeIds.Select(id =>
                    {
                        var p = context.RealToCS2(mapped.GetNode(id).Coordinate);
                        return new RoadPoint(p.X, p.Z);
                    }).ToArray();
                var forkSources = new Lazy<Dictionary<string, Cs2HorizontalCoordinate>>(() => graph.Nodes.ToDictionary(n => n.StableId,
                    n => context.LocalToCS2(n.Coordinate), StringComparer.Ordinal));
                OutsideConnectionRule? connections = ConnectionRule(request, planned);
                var beforeCleanup = report.ToArray();
                var motorwayMainlines = new HashSet<string>(facts.Where(p => p.Value.Class == RoadClass.Motorway && !p.Value.Link)
                    .Select(p => p.Key), StringComparer.Ordinal);
                bool hasHighways = (levels.Count > 0 || request.BridgeUnmappedCrossings && request.Includes(Layer.Water))
                    && facts.Values.Any(f => f.Highway);
                var probe = new HighwayFallback();
                var probeReport = new List<ReportEntry>(beforeCleanup);
                Task<(RoadsPlan Plan, List<ShortDeadEnds.Candidate> DeadEnds)>? probeCleanup = hasHighways
                    ? Task.Run(() => Clean(probe, probeReport, null), token) : null;
                var separate = Clean(null, report, progress);
                if (pass == 0 && separate.Plan.Submissions.Count > 0)
                    request.PlanningRoadCount?.Invoke(separate.Plan.Submissions.Count);
                if (pass == 0)
                {
                    if (!ground.IsCompleted) progress?.Report("Roads: waiting for water and terrain");
                    using (PlanTiming.Time(Feature, "waiting for the water and terrain"))
                        (water, terrain) = await ground.ConfigureAwait(false);
                }
                TerrainPlan? originalGround = hasHighways ? terrain?.CopyHeights() : null;
                if (pass == 0 && (hasHighways || water != null && (water.HasSea || water.HasInlandWater)))
                    beforeRoads = originalGround ?? terrain?.CopyHeights();
                Task<RoadsPlan>? comparison = probeCleanup == null ? null : Task.Run(async () =>
                {
                    var candidate = await probeCleanup.ConfigureAwait(false);
                    if (probe.Merges.Count == 0) return candidate.Plan;
                    TerrainPlan? trialGround = originalGround?.CopyHeights();
                    RoadsPlan trial = Profile(candidate.Plan, trialGround, probeReport, null);
                    CheckClearance(trial, trialGround == null ? null : new Func<double, double, double>(trialGround.HeightAt), probeReport);
                    return trial;
                }, token);
                // Restoring a ring usually leaves the merges elsewhere unchanged. Prepare the
                // previous choice on a private terrain copy while the normal comparison runs.
                var predictedMerges = previousMerges;
                var preparedProfile = predictedMerges != null && Environment.ProcessorCount >= 4 ? Task.Run(PrepareProfile, token) : null;

                ((RoadsPlan Plan, List<ShortDeadEnds.Candidate> DeadEnds) Cleaned, RoadsPlan Fitted, TerrainPlan? Ground, List<ReportEntry> Report)? PrepareProfile()
                {
                    try
                    {
                        TerrainPlan? guessGround = originalGround?.CopyHeights();
                        var guessReport = new List<ReportEntry>(beforeCleanup);
                        var cleaned = Clean(new HighwayFallback(predictedMerges), guessReport, null);
                        RoadsPlan fitted = Profile(cleaned.Plan, guessGround, guessReport, null);
                        return (cleaned, fitted, guessGround, guessReport);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException || ex is OutOfMemoryException))
                    {
                        request.Log?.Invoke("Highway fallback could not prepare the previous profile: " + ex.Message);
                        return null;
                    }
                }
                RoadsPlan profile = Profile(separate.Plan, terrain, report, progress);
                var deadEnds = separate.DeadEnds;
                IReadOnlyList<string> highwayMergeReasons = separate.Plan.HighwayMergeReasons;
                IReadOnlyList<(string Tunnel, string Carrier)> tunnelCarriers = separate.Plan.TunnelCarriers;
                int highwayJunctionsRetained = 0;
                RoadsPlan? completed = null;
                giveWay = null;
                if (water != null || terrain != null)
                    completed = Finish(profile, deadEnds, terrain, report, progress, out giveWay);
                if (comparison != null)
                {
                    RoadsPlan merged = await comparison.ConfigureAwait(false);
                    if (probe.Merges.Count > 0)
                    {
                        // Compare the fitted deck heights. Clearance repair mutates its input;
                        // keep the original profile for the submission stages if it is selected.
                        RoadsPlan check = completed ?? new RoadsPlan(profile.Submissions.Select(p => p.CopyGeometry()));
                        List<ReportEntry> checkReport = report;
                        if (completed == null)
                        {
                            checkReport = new List<ReportEntry>(report);
                            CheckClearance(check, null, checkReport);
                        }
                        if (HighwayFallback.HasProblem(check, checkReport))
                        {
                            var selectedMerges = HighwayFallback.Select(check, merged, probe.Merges, pieces.Select(p => p.Item1), checkReport);
                            request.Log?.Invoke($"Highway fallback considered {probe.Merges.Count} pre-ticket stretches, with {check.ClearanceConflicts.Count} clearance conflicts separated and {merged.ClearanceConflicts.Count} in the merge trial. Selected {selectedMerges.Count} local merges.");
                            if (selectedMerges.Count > 0)
                            {
                                TerrainPlan? separateGround = terrain?.CopyHeights();
                                var separateReport = report.ToArray();
                                await TryRetain(selectedMerges).ConfigureAwait(false);

                                async Task TryRetain(IReadOnlyList<(HighwayMerge Merge, string Reason, bool Grade)> choices)
                                {
                                    (RoadsPlan Plan, List<ShortDeadEnds.Candidate> DeadEnds) retained;
                                    RoadsPlan fitted;
                                    var ready = preparedProfile != null && SameMerges(predictedMerges!, choices)
                                        ? await preparedProfile.ConfigureAwait(false) : null;
                                    if (ready.HasValue)
                                    {
                                        request.Log?.Invoke("Highway fallback reused the selected profile prepared during the roundabout replan");
                                        var (cleaned, prepared, preparedGround, preparedReport) = ready.Value;
                                        if (preparedGround != null) terrain!.RestoreHeights(preparedGround);
                                        report.Clear(); report.AddRange(preparedReport);
                                        retained = cleaned;
                                        fitted = prepared;
                                    }
                                    else
                                    {
                                        if (originalGround != null) terrain!.RestoreHeights(originalGround);
                                        report.Clear(); report.AddRange(beforeCleanup);
                                        retained = Clean(new HighwayFallback(choices), report, progress);
                                        fitted = Profile(retained.Plan, terrain, report, progress);
                                    }
                                    RoadsPlan joined = Finish(fitted, retained.DeadEnds, terrain, report, progress, out ChannelGiveWay? joinedChannels);
                                    // One merge can change the neighbouring approaches. Test the
                                    // combined layout before committing it, using the same final check.
                                    if (joined.ClearanceConflicts.Count <= check.ClearanceConflicts.Count)
                                    {
                                        highwayMergeReasons = retained.Plan.HighwayMergeReasons;
                                        tunnelCarriers = retained.Plan.TunnelCarriers;
                                        highwayJunctionsRetained = retained.Plan.HighwayJunctionsRetained;
                                        completed = joined;
                                        giveWay = joinedChannels;
                                        previousMerges = choices;
                                        return;
                                    }
                                    var grades = choices.Where(c => c.Grade).ToArray();
                                    if (grades.Length > 0 && grades.Length < choices.Count)
                                    {
                                        await TryRetain(grades).ConfigureAwait(false);
                                        return;
                                    }
                                    if (separateGround != null) terrain!.RestoreHeights(separateGround);
                                    report.Clear(); report.AddRange(separateReport);
                                    request.Log?.Invoke($"Highway fallback kept the separate plan because the combined merges would add clearance conflicts ({check.ClearanceConflicts.Count} to {joined.ClearanceConflicts.Count})");
                                }
                            }
                        }
                    }
                }
                if (preparedProfile != null) await preparedProfile.ConfigureAwait(false);
                plan = completed ?? Finish(profile, deadEnds, terrain, report, progress, out giveWay);
                if (highwayMergeReasons.Count > 0 || highwayJunctionsRetained > 0)
                    request.Log?.Invoke($"Highway fallback applied {highwayMergeReasons.Count} local pairs and {highwayJunctionsRetained} approach junctions, leaving {plan.ClearanceConflicts.Count} clearance conflicts");

                (RoadsPlan Plan, List<ShortDeadEnds.Candidate> DeadEnds) Clean(HighwayFallback? fallback, List<ReportEntry> report,
                    IProgress<string>? branchProgress)
                {
                    branchProgress?.Report("Roads: cleaning up junctions and short pieces");
                    var deadEnds = new List<ShortDeadEnds.Candidate>();
                    using (PlanTiming.Time(Feature, "clean-up" + passName))
                        return (RoadsCleanup.Run(pieces, catalogue, report, branchProgress, facts,
                            leaveOutAlongside: request.LeaveOutServiceAlongside, deadEnds: deadEnds,
                            surfaceBlocks: (surfaceMerged, surfaceLeft, surfaceOrigins, keepCarriageways),
                            restrictedJunctions: restrictedJunctions, viaWays: viaWays, fallback: fallback,
                            widthsWithoutLaneFill: widthsWithoutLaneFill), deadEnds);
                }

                RoadsPlan Profile(RoadsPlan built, TerrainPlan? terrain, List<ReportEntry> report, IProgress<string>? branchProgress)
                {
                    if (pass == 0 && terrain != null)
                    {
                        // Decision of 2026-11-14 (Honolulu H-1): motorways and trunk roads keep the cuttings the terrain smoothing filled in.
                        var cutting = new HashSet<string>(planned.Where(r => Cuttings.Carries(r.Way.Semantics.Highway) && !levels.ContainsKey(SourceId(r.Way))).Select(r => SourceId(r.Way)), StringComparer.Ordinal);
                        using (PlanTiming.Time(Feature, "cuttings"))
                        {
                            (double length, double deepest) = Cuttings.Carve(terrain, built.Submissions.Where(s => cutting.Contains(s.SourceId))
                                .Select(s => (s, (widths.TryGetValue(s.PrefabId, out double w) ? w : 16d) / 2d)), water);
                            terrain.ForgetUnsmoothed();
                            ReportEntry? note = Cuttings.Note(length, deepest);
                            if (note != null) report.Add(note);
                        }
                    }
                    // Bridges get their elevation profile over the roads and water beneath them, then tunnels
                    // theirs under the ground, water and roads above them.
                    Func<double, double, double>? heights = terrain == null ? null : new Func<double, double, double>(terrain.HeightAt);
                    using (PlanTiming.Time(Feature, "bridges and tunnels" + passName))
                        // Ticket #99: stretches over a creek, river or canal without a mapped bridge become short bridges first.
                        built = WaterCrossings.PlanBridges(built, levels, catalogue, heights, water, report, branchProgress, request.MapSizeMetres, request.BridgeUnmappedCrossings, motorwayMainlines, explicitTunnels);
                    if (catalogue.RoadBuilderTypes.Count != 0)
                    {
                        // The water and grade planners can elevate or lower a previously ground-level
                        // piece. If its prefab lacks that composition, keep its whole block vanilla.
                        var unsupported = new HashSet<string>(built.Submissions.Where(s => s.Level != 0
                                && CustomChoice(s) is { } type && (s.Level > 0 ? !type.SupportsElevated : !type.SupportsTunnel))
                            .Select(s => s.PieceId), StringComparer.Ordinal);
                        foreach (RoadSubmission s in built.Submissions)
                            if (unsupported.Contains(s.PieceId) && CustomChoice(s) != null)
                                s.PrefabId = choiceOf[s.SourceId].VanillaFallback!.PrefabId;

                        RoadType? CustomChoice(RoadSubmission s) => choiceOf.TryGetValue(s.SourceId, out RoadTypeChoice? choice)
                            && choice.Best.IsRoadBuilder && choice.Best.PrefabId == s.PrefabId ? choice.Best : null;
                    }
                    using (PlanTiming.Time(Feature, "raised twins and shapes" + passName))
                    {
                        // Raised carriageways overlapping their opposite one drop a lane (planned heights stay valid).
                        built = RaisedTwins.Narrow(built, catalogue, report, facts);
                        // Raised pieces leaving a junction beside another road turn away from it (the game's invalid-shape rule).
                        built = RaisedShape.Fix(built, catalogue, report, secondaryLinks, heights);
                        // A deck piece climbing steeper than the game's 20% (two parts of the bridge plan meeting) has its lower side raised (ticket #110).
                        DeckClearance.SmoothSteps(built, catalogue, heights, report);
                    }
                    token.ThrowIfCancellationRequested();
                    return built;
                }

                RoadsPlan Finish(RoadsPlan built, List<ShortDeadEnds.Candidate> deadEnds, TerrainPlan? terrain, List<ReportEntry> report,
                    IProgress<string>? branchProgress, out ChannelGiveWay? channels)
                {
                    Func<double, double, double>? heights = terrain == null ? null : new Func<double, double, double>(terrain.HeightAt);
                    IReadOnlyList<WaterCrossing> crossings = built.WaterCrossings;
                    HashSet<RoadSubmission>? causeways = water != null && terrain != null && beforeRoads != null
                        ? WaterCrossings.BuildCauseways(built, catalogue, water, terrain, beforeRoads, report) : null;
                    // Off planned water, and each piece with the shorter parts the Mod hands over again if the game refuses it.
                    // Cut at the edge of the playable area too.
                    channels = water != null && terrain != null ? new ChannelGiveWay() : null;
                    // Two roads on one line between the same two junctions become one, and a road the map joins to another
                    // but that was left ending on it is joined, before the plan is finished.
                    branchProgress?.Report("Roads: checking for doubled roads" + passName);
                    using (PlanTiming.Time(Feature, "doubled roads" + passName))
                    {
                        var highwayOf = mapped.Ways.GroupBy(SourceId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Semantics.Highway, StringComparer.Ordinal);
                        DoubledRoads.Result doubled = DoubledRoads.Apply(built, catalogue, report, heights, road => highwayOf.TryGetValue(road.SourceId, out string? highway) ? highway : null);
                        LostJoins.Result joins = LostJoins.Apply(built, catalogue, request.MapSizeMetres, report, LostJoins.JoinedInSource(graph), heights);
                        doubledNote = doubled.Note() + (joins.Note().Length == 0 ? string.Empty : (doubled.Note().Length == 0 ? string.Empty : ". ") + joins.Note());
                    }
                    // A roundabout's ring and approach roads keep their pieces: the game's roundabout was fitted to them.
                    branchProgress?.Report("Roads: checking junction shapes" + passName);
                    using (PlanTiming.Time(Feature, "finish" + passName))
                        built = RoadsFinish.Run(built, catalogue, water, report, heights, request.MapSizeMetres, connections: connections, turnSharpEnds: request.TurnSharpEnds, commonStems: request.CommonStems, crossings: crossings, giveWay: channels,
                            repairFolds: request.RepairFolds, choices: FoldChoices, progress: m => branchProgress?.Report(m),
                            keepForFolds: s => nearRoundabout.Contains(s.SourceId),
                            highway: s => facts.TryGetValue(s.SourceId, out var f) && f.Highway,
                            highwayRamp: s => facts.TryGetValue(s.SourceId, out var f) && f.Highway && f.Link,
                            keepForStems: s => facts.TryGetValue(s.SourceId, out var f) && f.Highway
                                && (viaWays.Contains(s.SourceId) || restrictedJunctions.Contains(s.StartEndpoint) || restrictedJunctions.Contains(s.EndEndpoint)),
                            surfaceStreet: SurfaceStreets.IsBlock, causeways: causeways, rampCourse: RampCourse, forkWithinSource: (id, point) =>
                                !forkSources.Value.TryGetValue(id, out var mappedNode)
                                || StreetScores.Distance(point, new RoadPoint(mappedNode.X, mappedNode.Z)) <= StreetScores.MaximumEndMove);
                    using (PlanTiming.Time(Feature, "short dead ends" + passName))
                        ShortDeadEnds.Restore(built, deadEnds, catalogue, water, terrain, request.MapSizeMetres, report, mapped, context);
                    built.ControlSources = controlSources;
                    built.MapEdgeEnds = MapEdgeEnds(built, planned);
                    if (terrain != null && water != null)
                        using (PlanTiming.Time(Feature, "bridge approaches on embankments"))
                            BridgeEmbankments.Apply(built, levels, catalogue, water, terrain, report, acquired.Source == RoadSource.OpenStreetMap
                                ? mappedSelected.Where(w => w.Semantics.IsBridge).Select(SourceId) : Enumerable.Empty<string>());
                    CheckClearance(built, heights, report);
                    return built;
                }

                IEnumerable<RoadType> FoldChoices(RoadSubmission s)
                {
                    if (SurfaceStreets.IsBlock(s)) return Enumerable.Empty<RoadType>();
                    if (!choiceOf.TryGetValue(s.SourceId, out RoadTypeChoice? choice)) return Enumerable.Empty<RoadType>();
                    if (choice.Best.IsRoadBuilder) return Enumerable.Empty<RoadType>();
                    var options = new[] { choice.Best }.Concat(choice.NarrowerAlternatives);
                    if (facts.TryGetValue(s.SourceId, out var fact) && fact.Highway)
                        options = options.Where(t => Highways.AllowsType(fact, t));
                    // Preserve a raised secondary ramp's street type in the later fold repair, too.
                    return s.Level > 0 && secondaryLinks.Contains(s.SourceId)
                        ? options.Where(t => RoadTypeFamilies.Of(t) == RoadTypeFamily.Street) : options;
                }

                void CheckClearance(RoadsPlan built, Func<double, double, double>? finalGround, List<ReportEntry> report)
                {
                    using (PlanTiming.Time(Feature, "clearance"))
                    {
                        // Fitting, narrowing and embankments can change the overlapping parts of the roads.
                        var overlaps = Clearance.Overlaps(built.Submissions,
                            s => widths.TryGetValue(s.PrefabId, out double width) ? width : 8d, finalGround ?? ((x, z) => 0d));
                        DeckClearance.Raise(built, catalogue, finalGround, report, levels, finalOverlaps: overlaps);
                        if (interchangeLinks.Count != 0)
                            DeckClearance.Raise(built, catalogue, finalGround, report, levels, interchangeLinks, overlaps);
                        built.ClearanceConflicts = Clearance.Check(built, catalogue, finalGround, report, overlaps);
                    }
                }
                if (pass == 0 && roundabouts.Count != 0)
                {
                    IReadOnlyDictionary<string, string> unfit;
                    using (PlanTiming.Time(Feature, "roundabouts that do not fit" + passName))
                        unfit = RoundaboutsLayer.Unfit(plan, roundabouts, catalogue);
                    if (unfit.Count != 0)
                    {
                        keep = unfit;
                        report.RemoveRange(beforeRings, report.Count - beforeRings);
                        continue;
                    }
                }
                plan.ForceInvalidShape = request.ForceInvalidShape;
                plan.ForceNotEnoughClearance = request.ForceNotEnoughClearance;
                plan.ForceInWater = request.ForceInWater;
                var borderEnds = new HashSet<string>(plan.MapEdgeEnds.Select(e => e.Endpoint), StringComparer.Ordinal);
                plan.AlternativePlanner = new RoadAlternativePlanner(plan, catalogue, FoldChoices,
                    s => SurfaceStreets.IsBlock(s) || nearRoundabout.Contains(s.SourceId) || borderEnds.Contains(s.StartEndpoint) || borderEnds.Contains(s.EndEndpoint),
                    water, request.MapSizeMetres, terrain == null ? null : new Func<double, double, double>(terrain.HeightAt),
                    // A street the Rail Layer gave the tram variant of its Road Builder type keeps that type's fallback.
                    s => choiceOf.TryGetValue(s.SourceId, out RoadTypeChoice? choice) && (choice.Best.PrefabId == s.PrefabId
                        || tramVariantOf.TryGetValue(s.PrefabId, out string? plain) && plain == choice.Best.PrefabId)
                        ? choice.VanillaFallback : null);
                plan.Source = acquired.Source;
                plan.SourceNote = acquired.Note;
                using (PlanTiming.Time(Feature, "signals, crossings, restrictions and turning places" + passName))
                    if (acquired.Source == RoadSource.OpenStreetMap)
                    {
                        // Pedestrian crossings live on node tags, which the network above was compiled without.
                        plan.CrossingSources = CrossingSource.Read(dataset, selected, context, SourceId);
                        plan.AlleySources = selected.Where(w => w.Semantics.Highway == "service").Select(SourceId).Distinct(StringComparer.Ordinal).ToArray();
                        // Turn restrictions are relations, which the network above was compiled without.
                        plan.RestrictionSources = TurnRestrictionSource.Read(mapped, context);
                        // So do turning circles and loops.
                        plan.TurningSources = TurningPlaceSource.Read(dataset, selected, context, SourceId);
                    }
                plan.DerivedNameSources = planned.Where(r => RoadNamesReport.HasDerivedName(r.Way)).Select(r => SourceId(r.Way)).Distinct(StringComparer.Ordinal).ToArray();
                plan.RoundaboutSources = roundabouts;
                plan.SourceGraph = graph;
                plan.SourceContext = context;
                plan.ScaleAdvice = MeasureScale(graph, ways, catalogue, context, request.DetailLevel, streetLanes);
                plan.SourceLevels = levels;
                plan.TunnelCarriers = tunnelCarriers;
                plan.CycleLanes = (cycleLanes, cycleLaneTypes);
                if (acquired.Source == RoadSource.OpenStreetMap) plan.SourceDataset = mapped;
                else plan.TilesDataset = mapped;
                using (PlanTiming.Time(Feature, "highway scores"))
                    plan.HighwayScoreNote = HighwayScores.Measure(plan, facts, catalogue, highwayMergeReasons, originalHighwayPieces,
                        request.Log) + (highwayJunctionsRetained == 0 ? "" : $". Highway approach junctions kept merged: {highwayJunctionsRetained}");
                break;
            }

            // Two roads that leave a junction and cross again are aimed apart, before overlapping streets are narrowed and the crossings counted.
            using (PlanTiming.Time(Feature, "roads crossing beside a junction"))
            {
                int uncrossed = DoubledRoads.Uncross(plan, report, terrain == null ? null : new Func<double, double, double>(terrain.HeightAt));
                plan.DoubledNote = doubledNote + (uncrossed == 0 ? string.Empty : (doubledNote.Length == 0 ? string.Empty : ". ")
                    + "Roads crossing beside a junction: " + uncrossed + " pairs of roads left one junction and crossed each other again (the two sides of a divided street whose ends were merged); each is aimed straight from the junction, so they fan out");
            }
            int parallelOverlaps;
            using (PlanTiming.Time(Feature, "narrowing streets"))
                parallelOverlaps = SurfaceStreets.NarrowStreetTypes(plan, catalogue, report, preserveApproach!);
            if (giveWay != null)
                using (PlanTiming.Time(Feature, "channels narrowed beside roads"))
                    giveWay.Apply(water!, terrain!);
            var sourceHighways = plan.SourceHighways();
            bool Highway(RoadSubmission s) => sourceHighways.TryGetValue(s.SourceId, out string highway) && Cuttings.Carries(highway);
            if (water?.HasInlandWater == true && terrain != null && beforeRoads != null)
                RoadsFinish.DryHighwayCulverts(plan, catalogue, water, Highway);

            if (terrain != null && beforeRoads != null)
                using (PlanTiming.Time(Feature, "highway grades"))
                    HighwayGrades.Smooth(plan, catalogue, terrain, beforeRoads, water, Highway, report, water != null && (water.HasSea || water.HasInlandWater)
                        ? new Action(() => ClearWater(water, terrain, beforeRoads)) : null,
                        s => sourceHighways.TryGetValue(s.SourceId, out string highway) && highway.EndsWith("_link", StringComparison.Ordinal),
                        request.Smoothing == Smoothing.Off ? null
                            : s => sourceHighways.TryGetValue(s.SourceId, out string highway) && highway == "primary",
                        protectSpill: request.Smoothing != Smoothing.Off && water?.HasSea == true);

            using (PlanTiming.Time(Feature, "motorway clearance"))
            {
                Func<double, double, double> heights = terrain == null ? (x, z) => 0d : terrain.HeightAt;
                RoadRepairWater? repairWater = water != null && (water.HasSea || water.HasInlandWater)
                    ? new RoadRepairWater(water, heights, plan.Submissions, ShapeModel.Widths(catalogue), recordFlowOrder: true) : null;
                HashSet<RoadSubmission> throughRepairs = RaisedTwins.Spread(plan, catalogue, sourceHighways, heights, report, repairWater);
                var steppedDecks = new HashSet<string>(plan.Submissions.Where(s => Highway(s)
                    && s.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, StringComparison.Ordinal)
                    && Math.Abs(s.EndHeightMetres - s.StartHeightMetres) > Bridges.GameSteepestGrade * RoadsFinish.LengthOf(s)).Select(s => s.PieceId), StringComparer.Ordinal);
                throughRepairs.UnionWith(plan.Submissions.Where(s => steppedDecks.Contains(s.PieceId)));
                MotorwayClearance.Resolve(plan, catalogue, sourceHighways, heights, water, report, throughRepairs, repairWater);
                if (throughRepairs.Count > 0)
                    DeckClearance.SmoothSteps(plan, catalogue, heights, report, throughRepairs.Contains, repairWater);
                if (request.CommonStems)
                    PlannedRoadJoins.Run(plan, catalogue, sourceHighways, keepJoinSemantics, heights, repairWater, report);
                if (water != null)
                {
                    water.RoadGradeForecast = repairWater?.CachedForecast;
                    water.GroundBeforeRoadGrading = beforeRoads;
                }
            }

            void ClearWater(WaterPlan body, TerrainPlan ground, TerrainPlan original)
            {
                using (PlanTiming.Time(Feature, "road water clearance"))
                {
                    RoadQuays.Apply(plan, catalogue, body, ground, original, report);
                    RoadWaterClearance.Apply(plan, catalogue, body, ground, original, report);
                }
            }

            // Measure ground crossings on the streets we hand to the other layers.
            // Spreading roads and joining dead ends can clear earlier crossings.
            token.ThrowIfCancellationRequested();
            progress?.Report("Roads: checking " + plan.Submissions.Count.ToString("N0", CultureInfo.InvariantCulture) + " pieces for overlaps");
            using (PlanTiming.Time(Feature, "overlapping roads parted"))
                plan.SpreadNote = RoadSpread.Apply(plan, catalogue, terrain == null ? (Func<double, double, double>?)null : terrain.HeightAt, water, report).Note();
            using (PlanTiming.Time(Feature, "street scores"))
                plan.StreetScoreNote = StreetScores.Measure(plan, GroundCrossings.Report(plan.Submissions, report), parallelOverlaps);
            Tunnels.ReportOmissions(plan, report);
            // Last, so the map-edge, sea and clearance approximations of roads from tiles carry the tiles note too.
            if (acquired.Source == RoadSource.MapTiles) RoadSources.MarkFromTiles(report, firstEntry);

            progress?.Report("Roads: " + plan.Submissions.Count.ToString(CultureInfo.InvariantCulture) + " roads planned");
            return plan;
        }

        /// <summary>
        /// The level of a bridge or a road on a positive layer: its layer, at least 1 (a bridge
        /// without a layer tag is on layer 1). The level of a tunnel or a road below ground: its
        /// layer, at most -1 (a tunnel without a layer tag is on layer -1). Null for a road at ground level.
        /// </summary>
        private static int? GradeLevel(TransportWay way)
        {
            int layer = way.Semantics.Layer ?? 0;
            if (way.Semantics.IsBridge) return Math.Max(1, layer);
            if (Tunnels.IsMapped(way)) return Math.Min(-1, layer);
            return layer > 0 ? layer : (int?)null;
        }

        /// <summary>The road data from OpenStreetMap within the road download budget, or from the map tiles (RoadSources).</summary>
        internal static Task<AcquiredRoads> Acquire(ImportRequest request, MapCoordinateContext context, ISourceData source, IProgress<string>? progress, CancellationToken token) =>
            RoadSources.AcquireAsync(request, context, source, (budget, watch, t) => DownloadAsync(context, source, progress, t, budget, watch), progress, token);

        /// <summary>The OpenStreetMap download: the data, and which earlier download stood in for it when the servers did not answer (empty when none did).</summary>
        internal sealed class OsmDownload
        {
            public OsmDownload(TransportDataset dataset, string standIn) { Dataset = dataset; StandIn = standIn; }
            public TransportDataset Dataset { get; }
            public string StandIn { get; }
        }

        /// <param name="budget">How long the download may take; null for the downloader's default.</param>
        /// <param name="watch">Told what each try is doing, or null.</param>
        internal static async Task<OsmDownload> DownloadAsync(MapCoordinateContext context, ISourceData source, IProgress<string>? progress, CancellationToken token,
            Providers.Networking.DownloadBudget? budget = null, Action<Providers.Networking.DownloadAttempt>? watch = null)
        {
            OsmTransportRequestPlan plan = new OpenStreetMapTransportProvider().Plan(context, CacheEpoch);
            var parser = new OsmXmlTransportParser();
            var parts = new List<TransportDataset>();
            var standIns = new List<string>();
            for (int i = 0; i < plan.Slices.Count; i++)
            {
                progress?.Report("Roads: downloading OpenStreetMap roads (" + (i + 1) + " of " + plan.Slices.Count + ")");
                plan.Slices[i].Request.Budget = budget;
                plan.Slices[i].Request.Watch = watch;
                SourceResponse response = await source.FetchAsync(plan.Slices[i].Request, token).ConfigureAwait(false);
                if (!response.Succeeded)
                    throw new RoadDownloadException("the OpenStreetMap road download failed (" + response.Failure + ")");
                progress?.Report("Roads: reading OpenStreetMap roads");
                try
                {
                    using (Stream stream = response.OpenRead())
                        parts.Add(parser.Parse(stream, token));
                }
                catch (Exception ex) when (response.IsStandIn && !(ex is OperationCanceledException))
                {
                    // An older download that this version cannot read counts as no download.
                    throw new RoadDownloadException("the OpenStreetMap road download failed, and " + response.Note + " could not be read (" + ex.Message + ")");
                }
                if (response.IsStandIn) standIns.Add(response.Note);
            }
            return new OsmDownload(TransportDataset.Merge(parts), string.Join("; ", standIns.Distinct()));
        }

        // The selected ways with their nodes, without the tags that would split roads at signals
        // and crossings, without relations, and at ground level: junctions come from shared nodes only.
        // Distinct nodes at one position become one junction (RoadsCleanup); ways left with a single
        // position are returned in collapsed.
        internal static TransportDataset AtGroundLevel(TransportDataset dataset, IReadOnlyList<TransportWay> selected, out long[] collapsed)
        {
            var nodeIds = new HashSet<long>(selected.SelectMany(w => w.OrderedNodeIds));
            var motorwayNodes = new HashSet<long>(selected.Where(w => w.Semantics.Highway == "motorway").SelectMany(w => w.OrderedNodeIds));
            (TransportNode[] nodes, TransportWay[] ways, long[] lost) = RoadsCleanup.MergeCoincidentNodes(
                dataset.Nodes.Where(n => nodeIds.Contains(n.OsmNodeId)).Select(n => new TransportNode(n.OsmNodeId, n.Coordinate)),
                selected.Select(w => new TransportWay(w.OsmWayId, w.OrderedNodeIds, w.Tags.Where(t => !GradeTags.Contains(t.Key)))),
                ids => ids.Any(motorwayNodes.Contains));
            collapsed = lost;
            IEnumerable<TransportSourceDisposition> represented =
                nodes.Select(n => new TransportSourceDisposition(TransportSourceElementType.Node, n.OsmNodeId, TransportSourceDispositionKind.Represented, "main-road-node"))
                .Concat(ways.Select(w => new TransportSourceDisposition(TransportSourceElementType.Way, w.OsmWayId, TransportSourceDispositionKind.Represented, "main-road")));
            return new TransportDataset(nodes, ways, Array.Empty<TransportRelation>(), represented);
        }

        // One piece of a road between two junctions (a graph edge), fitted with as few curves as
        // the game can build (RoadCurveFit); curves inside the piece meet at "<edge>:joint:<i>".
        private static IEnumerable<RoadSubmission> Submit(PlannedRoad road, TransportGraphEdge edge, CanonicalTransportGraph graph,
            MapCoordinateContext context, RoadType type, bool reverseType = false)
        {
            if (edge.Shape.Count < 2) yield break;
            RoadPoint from = Cs2(context, graph.GetNode(edge.FromNodeId).Coordinate);
            RoadPoint to = Cs2(context, graph.GetNode(edge.ToNodeId).Coordinate);
            var line = edge.Shape.Select(p => Cs2(context, p.Coordinate)).ToList();
            line[0] = from; line[line.Count - 1] = to;
            List<RoadCurveFit.Cubic> fitted = RoadCurveFit.Fit(line, type.WidthMeters / 2d);
            if (fitted.Count == 0) yield break;

            var curves = new List<Curve>(fitted.Count + 1);
            for (int i = 0; i < fitted.Count; i++)
            {
                RoadCurveFit.Cubic s = fitted[i];
                curves.Add(new Curve(
                    i == 0 ? edge.FromNodeId : edge.StableId + ":joint:" + i.ToString(CultureInfo.InvariantCulture),
                    i == fitted.Count - 1 ? edge.ToNodeId : edge.StableId + ":joint:" + (i + 1).ToString(CultureInfo.InvariantCulture),
                    i == 0 ? from : s.A, s.B, s.C, i == fitted.Count - 1 ? to : s.D));
            }
            // A piece that starts and ends at the same junction (a loop) is cut in half: the game
            // cannot build a road from a node to itself.
            if (curves.Count == 1 && curves[0].StartId == curves[0].EndId)
            {
                Curve loop = curves[0];
                curves = loop.Halves(edge.StableId + ":joint:half").ToList();
            }

            bool reverse = reverseType || edge.Oneway == TransportOnewayDirection.Reverse;
            if (reverse) curves = curves.Select(c => c.Reversed()).Reverse().ToList();
            foreach (Curve c in curves)
                yield return new RoadSubmission(road.Feature, SourceId(road.Way), edge.StableId, type.PrefabId,
                    c.StartId, c.EndId, c.A, c.B, c.C, c.D, RoadNamesReport.StreetName(road.Way));
        }

        private static RoadPoint Cs2(MapCoordinateContext context, LocalCoordinate local)
        {
            Cs2HorizontalCoordinate p = context.LocalToCS2(local);
            return new RoadPoint(p.X, p.Z);
        }

        // OpenStreetMap: motorways are one-way unless tagged otherwise; roundabouts are one-way.
        private static bool IsOneWay(TransportWaySemantics s, RoadClass roadClass)
        {
            if (s.Oneway == TransportOnewayDirection.Forward || s.Oneway == TransportOnewayDirection.Reverse) return true;
            return s.Oneway == TransportOnewayDirection.Unspecified && roadClass == RoadClass.Motorway;
        }

        // The ends RoadsFinish cut at the map edge, once each, with the road's class.
        private static IReadOnlyList<RoadMapEdgeEnd> MapEdgeEnds(RoadsPlan plan, List<PlannedRoad> planned)
        {
            var roads = planned.GroupBy(r => SourceId(r.Way), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var ends = new List<RoadMapEdgeEnd>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions)
                foreach ((string id, RoadPoint at) in new[] { (s.StartEndpoint, s.Start), (s.EndEndpoint, s.End) })
                {
                    if (!id.StartsWith("map-edge:", StringComparison.Ordinal) || !seen.Add(id)) continue;
                    roads.TryGetValue(s.SourceId, out PlannedRoad? road);
                    bool main = road != null && (road.Class == RoadClass.Motorway || road.Class == RoadClass.MotorwayLink || road.Class == RoadClass.Trunk || road.Class == RoadClass.Primary);
                    ends.Add(new RoadMapEdgeEnd(s.Feature, s.SourceId, id, at, road?.Way.Semantics.Highway ?? string.Empty, main));
                }
            return ends;
        }

        /// <summary>At most this many road outside connections (a divided road's carriageways count once).</summary>
        public const int OutsideConnectionCap = 24;

        private static bool SameMerges(IReadOnlyList<(HighwayMerge Merge, string Reason, bool Grade)> first,
            IReadOnlyList<(HighwayMerge Merge, string Reason, bool Grade)> second) => first.Count == second.Count
            && first.Zip(second, (a, b) => a.Grade == b.Grade && a.Reason == b.Reason && a.Merge.Raised == b.Merge.Raised
                && a.Merge.Start.Equals(b.Merge.Start) && a.Merge.End.Equals(b.Merge.End) && a.Merge.Sources.SetEquals(b.Merge.Sources)).All(same => same);

        // With the Outside connections Layer: motorways, then trunk, then primary roads end on the border; links and lesser roads at the edge.
        private static OutsideConnectionRule? ConnectionRule(ImportRequest request, List<PlannedRoad> planned)
        {
            if (!request.Includes(Layer.OutsideConnections)) return null;
            var roads = planned.GroupBy(r => SourceId(r.Way), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            return new OutsideConnectionRule(OutsideConnectionKind.Road,
                s => !roads.TryGetValue(s.SourceId, out PlannedRoad? r) || IsLink(r.Way) ? null
                    : r.Class == RoadClass.Motorway ? 0 : r.Class == RoadClass.Trunk ? 1 : r.Class == RoadClass.Primary ? 2 : (int?)null,
                s => roads.TryGetValue(s.SourceId, out PlannedRoad? r) ? r.Way.Semantics.Highway : string.Empty,
                OutsideConnectionCap)
            {
                // Ticket 186: a place with no main road at its edge (Yosemite) still needs a road connection.
                Fallbacks = new Func<RoadSubmission, int?>[]
                {
                    s => !roads.TryGetValue(s.SourceId, out PlannedRoad? r) || IsLink(r.Way) ? null
                        : r.Class == RoadClass.Secondary ? 3 : r.Class == RoadClass.Tertiary ? 4 : (int?)null,
                    s => !roads.TryGetValue(s.SourceId, out PlannedRoad? r) || IsLink(r.Way) ? null
                        : r.Class == RoadClass.Unclassified || r.Class == RoadClass.Residential ? 5 : (int?)null
                }
            };
        }

        // The scale recommended from a road graph (ScaleAdvice), each way judged by the road type it gets in the planning loop above.
        private static ScaleAdvice? MeasureScale(CanonicalTransportGraph graph, IReadOnlyDictionary<long, TransportWay> ways, RoadCatalogue catalogue,
            MapCoordinateContext context, DetailLevel detail, IReadOnlyDictionary<long, int?> streetLanes) =>
            ScaleAdvice.Measure(graph, id => ways.TryGetValue(id, out TransportWay? way)
                ? TypeOf(catalogue, way, streetLanes.TryGetValue(id, out int? count) ? count : null)?.Best : null,
                context.GeometryProfile.RealWorldWidthMeters / 2d,
                detail, catalogue.Types.Any(t => t.IsRoadBuilder));

        /// <summary>
        /// The scale recommended for the 1:1 area around the request's centre, from its OpenStreetMap
        /// roads alone (no planning): the roads the Detail level selects, split at shared nodes.
        /// </summary>
        internal static async Task<ScaleAdvice?> SuggestScaleAsync(ImportRequest request, ISourceData source, IProgress<string>? progress, CancellationToken token)
        {
            MapCoordinateContext context = MapCoordinateContext.CreateSquare(request.Centre, request.MapSizeMetres, 0d, 1d);
            OsmDownload download = await DownloadAsync(context, source, progress, token,
                Providers.Networking.DownloadBudget.ForBusyServers(request.RoadDownloadBudget, request.RoadRetryPause)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            progress?.Report("Scale: measuring the street pieces between junctions");
            RoadSelection selection = RoadSelection.Select(download.Dataset, request.DetailLevel, request.RoadClasses);
            CanonicalTransportGraph graph = new TransportTopologyCompiler().Compile(AtGroundLevel(download.Dataset, selection.Included, out _), context);
            token.ThrowIfCancellationRequested();
            return MeasureScale(graph, selection.Included.ToDictionary(w => w.OsmWayId), request.RoadCatalogue!, context, request.DetailLevel,
                FillStreetLanes(selection.Included));
        }

        // Each mapped way casts one vote. A null value marks an unchanged member of a street with inferred lanes.
        private static Dictionary<long, int?> FillStreetLanes(IReadOnlyList<TransportWay> ways)
        {
            var inferred = new Dictionary<long, int?>();
            var streets = ways.Where(w => !string.IsNullOrWhiteSpace(w.Semantics.Name)
                && RoadSelection.ClassOf(w.Semantics.Highway) != RoadClasses.Highways)
                .GroupBy(w => (Name: w.Semantics.Name.Trim().ToUpperInvariant(), w.Semantics.Highway, w.Semantics.IsRoundabout,
                    OneWay: IsOneWay(w.Semantics, RoadSelection.RoadClassOf(w.Semantics.Highway))));
            foreach (var street in streets)
            {
                var byNode = street.SelectMany(w => w.OrderedNodeIds.Select(node => (node, w))).ToLookup(p => p.node, p => p.w);
                var visitedWays = new HashSet<long>();
                var visitedNodes = new HashSet<long>();
                foreach (TransportWay start in street)
                {
                    if (!visitedWays.Add(start.OsmWayId)) continue;
                    var component = new List<TransportWay> { start };
                    for (int i = 0; i < component.Count; i++)
                        foreach (long node in component[i].OrderedNodeIds)
                            if (visitedNodes.Add(node))
                                foreach (TransportWay neighbour in byNode[node])
                                    if (visitedWays.Add(neighbour.OsmWayId)) component.Add(neighbour);

                    if (component.Count < 2) continue;
                    var untagged = new HashSet<long>();
                    var counts = new List<int>();
                    RoadClass roadClass = RoadSelection.RoadClassOf(street.Key.Highway);
                    foreach (TransportWay way in component)
                    {
                        if (!way.Tags.Any(t => t.Key is "lanes" or "lanes:forward" or "lanes:backward" or "lanes:both_ways"))
                            untagged.Add(way.OsmWayId);
                        else if (RoadLanes.MappedPerDirection(roadClass, street.Key.OneWay, RoadTags(way)) is int mapped)
                            counts.Add(mapped);
                    }
                    if (untagged.Count == 0 || counts.Count == 0) continue;
                    int usual = counts.GroupBy(count => count).OrderByDescending(group => group.Count()).ThenBy(group => group.Key).First().Key;
                    foreach (TransportWay way in component)
                        inferred.Add(way.OsmWayId, untagged.Contains(way.OsmWayId) ? usual : (int?)null);
                }
            }
            return inferred;
        }

        // The road type a way gets in the planning loop above.
        private static RoadTypeChoice? TypeOf(RoadCatalogue catalogue, TransportWay way, int? inferred)
        {
            RoadClass roadClass = RoadSelection.RoadClassOf(way.Semantics.Highway);
            bool oneWay = IsOneWay(way.Semantics, roadClass);
            return TypeOf(catalogue, way, roadClass, oneWay, HasCycleLane(way.Semantics), inferred, out _);
        }

        private static RoadTypeChoice? TypeOf(RoadCatalogue catalogue, TransportWay way, RoadClass roadClass, bool oneWay, bool bike, int? inferred, out int lanes)
        {
            var tags = RoadTags(way);
            lanes = inferred ?? RoadLanes.PerDirection(roadClass, IsLink(way), oneWay, tags);
            return catalogue.FindStreet(roadClass, oneWay ? RoadDirection.OneWay : RoadDirection.TwoWay, lanes, bike, tags, GradeLevel(way) ?? 0);
        }

        private static Dictionary<string, string> RoadTags(TransportWay way)
        {
            var tags = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (TransportTag t in way.Tags) tags[t.Key] = t.Value;
            return tags;
        }

        // A painted cycle lane or a cycle track along the road (cycleway, cycleway:left/right/both).
        // Only the road type is influenced: the lane is part of the road, not a path of its own.
        internal static bool HasCycleLane(TransportWaySemantics s) =>
            new[] { s.Cycleway, s.CyclewayLeft, s.CyclewayRight, s.CyclewayBoth }.Any(v => v == "lane" || v == "track" || v == "opposite_lane" || v == "opposite_track");

        private static bool IsLink(TransportWay way) => way.Semantics.Highway.EndsWith("_link", StringComparison.Ordinal);

        internal static string FeatureName(TransportWay way)
        {
            string name = way.Semantics.Name.Length != 0 ? way.Semantics.Name : way.Semantics.Reference;
            return "road " + SourceId(way) + (name.Length != 0 ? " " + name : string.Empty) + " (" + way.Semantics.Highway + ")";
        }

        // Roads and paths read from map tiles have ids of their own, not OpenStreetMap way ids; so do
        // railways, from a reader of their own (ids counted apart from the roads').
        internal static string SourceId(TransportWay way) =>
            (way.Tags.Any(t => t.Key == VectorTileRoads.SourceTag) ? (way.Semantics.Railway.Length != 0 ? "tiles:rail:" : "tiles:road:") : "osm:way:") + way.OsmWayId.ToString(CultureInfo.InvariantCulture);

        private sealed class PlannedRoad
        {
            public PlannedRoad(TransportWay way, RoadClass roadClass, RoadTypeChoice choice, string feature, int lanes)
            {
                Way = way; Class = roadClass; Choice = choice; Feature = feature; Lanes = lanes;
            }
            public RoadTypeChoice Choice { get; set; }
            /// <summary>Travel lanes per direction (RoadLanes).</summary>
            public int Lanes { get; }
            public TransportWay Way { get; }
            public RoadClass Class { get; }
            public RoadType Type => Choice.Best;
            public string Feature { get; }
        }

        internal sealed class Curve
        {
            public Curve(string startId, string endId, RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d)
            {
                StartId = startId; EndId = endId; A = a; B = b; C = c; D = d;
            }
            public string StartId { get; }
            public string EndId { get; }
            public RoadPoint A { get; }
            public RoadPoint B { get; }
            public RoadPoint C { get; }
            public RoadPoint D { get; }

            public Curve Reversed() => new Curve(EndId, StartId, D, C, B, A);

            // De Casteljau at t = 0.5.
            public IEnumerable<Curve> Halves(string middleId)
            {
                RoadPoint ab = Mid(A, B), bc = Mid(B, C), cd = Mid(C, D);
                RoadPoint abc = Mid(ab, bc), bcd = Mid(bc, cd), m = Mid(abc, bcd);
                yield return new Curve(StartId, middleId, A, ab, abc, m);
                yield return new Curve(middleId, EndId, m, bcd, cd, D);
            }

            private static RoadPoint Mid(RoadPoint p, RoadPoint q) => new RoadPoint((p.X + q.X) * 0.5, (p.Z + q.Z) * 0.5);
        }

        internal sealed class RoadDownloadException : Exception
        {
            public RoadDownloadException(string message) : base(message) { }
        }
    }
}
