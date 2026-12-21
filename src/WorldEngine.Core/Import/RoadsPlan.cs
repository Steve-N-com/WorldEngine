using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>The roads of an Import, in the order the Mod hands them to the game.</summary>
    public sealed class RoadsPlan
    {
        public RoadsPlan(IEnumerable<RoadSubmission> submissions, int junctionsMerged = 0, int dividedRoadsMerged = 0, int dividedRoadsLeft = 0,
            int bridgesPlanned = 0, int bridgesSkipped = 0, int tunnelsPlanned = 0, int tunnelsSkipped = 0, IEnumerable<string>? derivedNameSources = null)
        {
            DerivedNameSources = new HashSet<string>(derivedNameSources ?? Array.Empty<string>(), StringComparer.Ordinal);
            Submissions = (submissions ?? throw new ArgumentNullException(nameof(submissions))).ToArray();
            JunctionsMerged = junctionsMerged;
            DividedRoadsMerged = dividedRoadsMerged;
            DividedRoadsLeft = dividedRoadsLeft;
            BridgesPlanned = bridgesPlanned;
            BridgesSkipped = bridgesSkipped;
            TunnelsPlanned = tunnelsPlanned;
            TunnelsSkipped = tunnelsSkipped;
        }

        /// <summary>
        /// How many tunnels (connected runs of tunnel pieces between ground-level roads) were given a
        /// depth profile. Their pieces come after the bridges' in <see cref="Submissions"/>, with
        /// <see cref="RoadSubmission.Level"/> below 0.
        /// </summary>
        public int TunnelsPlanned { get; }

        /// <summary>How many tunnels could not be lowered enough within the grade limits and were left out, with a reason in the report.</summary>
        public int TunnelsSkipped { get; }

        /// <summary>
        /// How many bridges (connected runs of bridge pieces between ground-level roads) were given
        /// an elevation profile. Their pieces come after every ground-level piece in
        /// <see cref="Submissions"/>, with <see cref="RoadSubmission.Level"/> above 0.
        /// </summary>
        public int BridgesPlanned { get; }

        /// <summary>How many bridges could not be given a profile within the grade limits and were left out, with a reason in the report.</summary>
        public int BridgesSkipped { get; }

        /// <summary>
        /// How many stretches of a divided road had their two one-way carriageways merged into one
        /// two-way road. Both carriageways say so in their Import report entries.
        /// </summary>
        public int DividedRoadsMerged { get; }

        /// <summary>
        /// How many recognised pairs of carriageways were left as two one-way roads (no matching
        /// two-way type, too far apart, ends that do not match, or a ramp leaving mid-run).
        /// </summary>
        public int DividedRoadsLeft { get; }

        public IReadOnlyList<RoadSubmission> Submissions { get; internal set; }

        /// <summary>Set the map's traffic side before the game creates lanes for the Roads Layer.</summary>
        public bool LeftHandTraffic { get; internal set; }

        // Only for deciding whether a parallel path belongs to the street. Physical
        // attachments and clashes still use the final course.
        internal Dictionary<RoadSubmission, RoadSubmission> BeforeSpread { get; } = new Dictionary<RoadSubmission, RoadSubmission>();

        internal string SpreadNote { get; set; } = string.Empty;
        public string StreetScoreNote { get; internal set; } = string.Empty;
        /// <summary>What <see cref="DoubledRoads"/> did, for the Layer's note.</summary>
        public string DoubledNote { get; set; } = string.Empty;
        public string HighwayScoreNote { get; internal set; } = string.Empty;
        internal IReadOnlyList<string> HighwayMergeReasons { get; set; } = Array.Empty<string>();
        internal int HighwayJunctionsRetained { get; set; }

        internal RoadAlternativePlanner? AlternativePlanner { get; set; }

        /// <summary>Plans alternatives only for pieces the game set aside, in submission order.</summary>
        public RoadAlternativeRounds AlternativesFor(IEnumerable<RoadSubmission> setAside) =>
            AlternativePlanner?.For(setAside) ?? new RoadAlternativeRounds(setAside, _ => Array.Empty<RoadAlternative>());

        public RoadSubmission? NarrowForShape(RoadSubmission piece) => AlternativePlanner?.NarrowForShape(piece);

        public RoadAlternative? TurnRefusedJoin(RoadSubmission piece, bool start, IReadOnlyList<RoadSubmission> arms,
            IReadOnlyDictionary<string, string> highways) => AlternativePlanner?.TurnRefusedJoin(piece, start, arms, highways);

        public bool KeepsMappedCourse(RoadSubmission piece, RoadPoint start, RoadPoint first, RoadPoint second, RoadPoint end) =>
            AlternativePlanner?.KeepsMappedCourse(piece, new RoadCurveFit.Cubic(start, first, second, end)) == true;

        public IReadOnlyList<RoadCensusCandidate> CensusCandidates(IReadOnlyList<RoadCensusRequest> requests, IReadOnlyList<RoadSubmission> placed) =>
            AlternativePlanner?.Census(requests, placed) ?? requests.Select(r =>
                new RoadCensusCandidate(r.Piece, new[] { r.Piece }, "original", "original course alone", 0, 0)).ToArray();

        public IEnumerable<RoadCensusCandidate> CensusJunctionCandidates(RoadSubmission piece, RoadSubmission neighbour, string endpoint) =>
            AlternativePlanner?.CensusJunction(piece, neighbour, endpoint) ?? Enumerable.Empty<RoadCensusCandidate>();

        public IReadOnlyDictionary<RoadSubmission, RoadServiceStub> ServiceStubsForRecovery() => GroundRoadRecovery.ServiceStubs(this);

        public IReadOnlyList<RoadCensusCandidate> GroundRecoveryCandidates(IReadOnlyList<RoadCensusRequest> refused,
            IReadOnlyList<RoadSubmission> placed, IReadOnlyDictionary<RoadSubmission, RoadServiceStub> serviceStubs) =>
            AlternativePlanner?.GroundRecovery(refused, placed, serviceStubs) ?? Array.Empty<RoadCensusCandidate>();

        public RoadCensusCandidate? GroundJunctionRecovery(RoadSubmission piece, RoadSubmission neighbour, string endpoint, RoadPoint mark) =>
            AlternativePlanner?.GroundJunctionRecovery(piece, neighbour, endpoint, mark);

        public static bool CanOmitRefusedServiceStub(string previewVerdict) => GroundRoadRecovery.IsShapeOrOverlap(previewVerdict);

        public IReadOnlyDictionary<string, string> SourceHighways() =>
            (SourceDataset?.Ways ?? TilesDataset?.Ways ?? Array.Empty<Transport.TransportWay>())
                .GroupBy(RoadsLayer.SourceId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Semantics.Highway, StringComparer.Ordinal);

        private Dictionary<string, HashSet<long>>? _sourceNodes;

        /// <summary>Whether the source roads share a node, including continuations of the same source way.</summary>
        public bool ShareSourceNode(RoadSubmission a, RoadSubmission b)
        {
            if (a.SourceId == b.SourceId) return true;
            _sourceNodes ??= (SourceDataset ?? TilesDataset)?.Ways.GroupBy(RoadsLayer.SourceId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => new HashSet<long>(g.SelectMany(w => w.OrderedNodeIds)), StringComparer.Ordinal);
            return _sourceNodes != null && _sourceNodes.TryGetValue(a.SourceId, out var first)
                && _sourceNodes.TryGetValue(b.SourceId, out var second) && first.Overlaps(second);
        }

        /// <summary>The downloaded OpenStreetMap ways the roads were selected from, for the Paths Layer; null for roads from map tiles.</summary>
        internal Transport.TransportDataset? SourceDataset { get; set; }

        /// <summary>
        /// The ways read from the map tiles the roads were selected from (their path ways included),
        /// for the Paths Layer; null for roads from OpenStreetMap. Kept apart from <see cref="SourceDataset"/>,
        /// whose absence tells the Road upgrades Layer the roads came from tiles (ticket #86).
        /// </summary>
        internal Transport.TransportDataset? TilesDataset { get; set; }

        internal IReadOnlyList<(string Tunnel, string Carrier)> TunnelCarriers { get; set; } = Array.Empty<(string, string)>();

        /// <summary>
        /// Ticket-118 (drivability check): the road graph the pieces were cut from (selected ways split at
        /// shared OpenStreetMap nodes, after roundabout rings were collapsed), with the map context that puts
        /// its coordinates in CS2 metres, and each bridge or tunnel way's level by source id. Read only by
        /// diagnostics; null until the Roads Layer has planned.
        /// </summary>
        public Transport.Topology.CanonicalTransportGraph? SourceGraph { get; internal set; }

        /// <summary>The map context of <see cref="SourceGraph"/>.</summary>
        public Geometry.MapCoordinateContext? SourceContext { get; internal set; }

        /// <summary>The Import scale recommended for this place from the planned roads (a Roads Layer note says it); null when no street piece lies between two junctions.</summary>
        public ScaleAdvice? ScaleAdvice { get; internal set; }

        /// <summary>Levels of bridge (above 0) and tunnel (below 0) source ways by source id; ground ways are absent.</summary>
        public IReadOnlyDictionary<string, int> SourceLevels { get; internal set; } = new Dictionary<string, int>();

        /// <summary>Planned roads with a painted cycle lane or cycle track (cycleway=lane|track), and how many of them got a road type with bike lanes.</summary>
        internal (int Roads, int WithBikeLanes) CycleLanes { get; set; }

        /// <summary>
        /// The request's <see cref="ImportRequest.ForceInvalidShape"/>: the Mod's second pass also
        /// switches the game's invalid-shape error off (docs/adr/0003-force-invalid-shape.md).
        /// </summary>
        public bool ForceInvalidShape { get; internal set; } = true;

        /// <summary>Where the roads came from: OpenStreetMap, or the map tiles when it did not answer.</summary>
        public RoadSource Source { get; internal set; } = RoadSource.OpenStreetMap;

        /// <summary>
        /// The traffic signals, stop signs and give-way signs mapped on the source road network's
        /// nodes, kept aside before the clean-up drops node tags (the Traffic control Layer attaches
        /// them to the planned junctions). Empty for roads from map tiles, which carry none.
        /// </summary>
        public IReadOnlyList<TrafficControlSource> ControlSources { get; internal set; } = Array.Empty<TrafficControlSource>();

        /// <summary>
        /// The turn restrictions (relations type=restriction) of the source road network, kept aside
        /// for the Traffic control Layer. Empty for roads from map tiles, which carry none.
        /// </summary>
        public IReadOnlyList<TurnRestrictionSource> RestrictionSources { get; internal set; } = Array.Empty<TurnRestrictionSource>();

        /// <summary>
        /// The pedestrian crossings mapped on the source road network's nodes (ticket #80), kept
        /// aside for the Traffic control Layer's crosswalks. Empty for roads from map tiles, which carry none.
        /// </summary>
        public IReadOnlyList<CrossingSource> CrossingSources { get; internal set; } = Array.Empty<CrossingSource>();

        internal HashSet<string> AdjustedShoreTransitions { get; } = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>The planned roads that are alleys and other service roads (highway=service), for the crosswalks. Empty for roads from map tiles.</summary>
        public IReadOnlyCollection<string> AlleySources { get; internal set; } = Array.Empty<string>();

        /// <summary>
        /// The planned roads with no name in the source whose <see cref="RoadSubmission.Name"/> was
        /// built from their signpost tags (<see cref="RoadNamesReport.HasDerivedName"/>), by source id.
        /// </summary>
        public IReadOnlyCollection<string> DerivedNameSources { get; internal set; }

        /// <summary>
        /// The turning circles and turning loops mapped on the source road network's nodes, kept
        /// aside before the clean-up drops node tags (the Cul-de-sacs Layer attaches them to the
        /// planned road ends). Empty for roads from map tiles, which carry none.
        /// </summary>
        public IReadOnlyList<TurningPlaceSource> TurningSources { get; internal set; } = Array.Empty<TurningPlaceSource>();

        /// <summary>
        /// The roundabouts mapped in the source road network and what the Roads Layer did with each
        /// (ring collapsed to one junction, kept as one-way roads, or skipped); mini-roundabout nodes
        /// too. Empty when the Roundabouts Layer was not asked for, and for roads from map tiles.
        /// </summary>
        public IReadOnlyList<RoundaboutSource> RoundaboutSources { get; internal set; } = Array.Empty<RoundaboutSource>();

        /// <summary>The Roads Layer note naming the source (and, for map tiles, why and what is approximate).</summary>
        public string SourceNote { get; internal set; } = string.Empty;

        /// <summary>
        /// The request's <see cref="ImportRequest.ForceNotEnoughClearance"/>: the Mod's second passes
        /// also switch the game's not-enough-clearance error off.
        /// </summary>
        public bool ForceNotEnoughClearance { get; internal set; } = true;

        /// <summary>
        /// The request's <see cref="ImportRequest.ForceInWater"/> for the Roads Layer (ticket #98): the Mod
        /// tries a part refused "in water" alone in a second pass once more with that error off. Off for
        /// plans of other Layers.
        /// </summary>
        public bool ForceInWater { get; internal set; }

        /// <summary>
        /// Road ends where a road was cut just inside the edge of the playable area; the main roads
        /// among them are where an outside connection belongs (ticket #60).
        /// </summary>
        public IReadOnlyList<RoadMapEdgeEnd> MapEdgeEnds { get; internal set; } = Array.Empty<RoadMapEdgeEnd>();

        /// <summary>
        /// Pieces taken on to the map border for an outside connection (the Outside connections
        /// Layer); empty without it. Their border ends are not in the cut ends' "cut at the map edge".
        /// </summary>
        public IReadOnlyList<PlannedOutsideConnection> OutsideConnections { get; internal set; } = Array.Empty<PlannedOutsideConnection>();

        /// <summary>Candidates for an outside connection that end at the edge instead, with why (Outside connections report).</summary>
        internal IReadOnlyList<ReportEntry> OutsideConnectionsLeftOut { get; set; } = Array.Empty<ReportEntry>();

        /// <summary>
        /// Pairs of planned pieces, at least one raised, whose footprints overlap with less height
        /// between their surfaces than the game's clearance for the two road types: the game refuses
        /// the upper one with "not enough clearance" (the Mod's second pass may force it).
        /// </summary>
        public IReadOnlyList<RoadClearanceConflict> ClearanceConflicts { get; internal set; } = Array.Empty<RoadClearanceConflict>();

        /// <summary>
        /// Ticket #99: every stretch of a ground-level road over planned water at least as long as the
        /// stretch RoadsFinish leaves out, with whether it was planned as a short bridge and, if not, why.
        /// </summary>
        public IReadOnlyList<WaterCrossing> WaterCrossings { get; internal set; } = Array.Empty<WaterCrossing>();

        /// <summary>
        /// How many pairs of junctions closer together than the game allows were merged into one.
        /// The roads involved say so in their Import report entries.
        /// </summary>
        public int JunctionsMerged { get; }
    }

    /// <summary>A road end where the road was cut just inside the edge of the playable area.</summary>
    public sealed class RoadMapEdgeEnd
    {
        public RoadMapEdgeEnd(string feature, string sourceId, string endpoint, RoadPoint position, string highway, bool mainRoad)
        {
            Feature = feature; SourceId = sourceId; Endpoint = endpoint; Position = position; Highway = highway; MainRoad = mainRoad;
        }
        public string Feature { get; }
        public string SourceId { get; }
        /// <summary>The cut end's endpoint id (a "map-edge:" id).</summary>
        public string Endpoint { get; }
        public RoadPoint Position { get; }
        /// <summary>The OpenStreetMap highway value of the road.</summary>
        public string Highway { get; }
        /// <summary>A motorway, trunk or primary road (or one of their links).</summary>
        public bool MainRoad { get; }
    }

    /// <summary>Two planned pieces stacked with too little height between them for the game.</summary>
    public sealed class RoadClearanceConflict
    {
        public RoadClearanceConflict(RoadSubmission upper, RoadSubmission lower, RoadPoint at, double gapMetres, double clearanceMetres)
        {
            Upper = upper; Lower = lower; At = at; GapMetres = gapMetres; ClearanceMetres = clearanceMetres;
        }
        public RoadSubmission Upper { get; }
        public RoadSubmission Lower { get; }
        public RoadPoint At { get; }
        /// <summary>Height of the upper surface over the lower one where they are closest.</summary>
        public double GapMetres { get; }
        /// <summary>The height the game needs between the two surfaces.</summary>
        public double ClearanceMetres { get; }
    }

    /// <summary>A horizontal position in CS2 metres (x east, z north of the map centre).</summary>
    public readonly struct RoadPoint
    {
        public RoadPoint(double x, double z) { X = x; Z = z; }
        public double X { get; }
        public double Z { get; }
        public override string ToString() => X.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "," + Z.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// One road handed to the game once: a cubic bezier from <see cref="Start"/> to <see cref="End"/>
    /// at ground level (or raised, see <see cref="Level"/>), and the road type to build it with. Submissions that meet share an endpoint
    /// identity and the exact same position, so the game joins them in one node.
    /// </summary>
    public sealed class RoadSubmission
    {
        public RoadSubmission(string feature, string sourceId, string pieceId, string prefabId,
            string startEndpoint, string endEndpoint, RoadPoint start, RoadPoint control1, RoadPoint control2, RoadPoint end, string name = "",
            string? predictedRefusal = null)
        {
            PredictedRefusal = string.IsNullOrWhiteSpace(predictedRefusal) ? null : predictedRefusal;
            Feature = feature ?? throw new ArgumentNullException(nameof(feature));
            Name = name ?? string.Empty;
            SourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
            PieceId = pieceId ?? throw new ArgumentNullException(nameof(pieceId));
            PrefabId = prefabId ?? throw new ArgumentNullException(nameof(prefabId));
            StartEndpoint = startEndpoint ?? throw new ArgumentNullException(nameof(startEndpoint));
            EndEndpoint = endEndpoint ?? throw new ArgumentNullException(nameof(endEndpoint));
            Start = start; Control1 = control1; Control2 = control2; End = end;
        }

        /// <summary>The source road's entry in the Import report.</summary>
        public string Feature { get; }

        /// <summary>
        /// The source road's street name, empty when it has none. Every piece of a road carries the
        /// same name. See <see cref="RoadNamesReport.StreetName"/> for the rule.
        /// </summary>
        public string Name { get; }

        /// <summary>The source road, for example "osm:way:123".</summary>
        public string SourceId { get; }

        /// <summary>The piece of the source road between two junctions (or a junction and an end).</summary>
        public string PieceId { get; internal set; }

        /// <summary>The road type's stable prefab identity from the road catalogue.</summary>
        public string PrefabId { get; internal set; }

        // A shared stem may use a different Road Builder type from either mapped arm.
        internal string? SharedStemVanillaPrefab { get; set; }

        /// <summary>
        /// Tram tracks the Rail Layer puts on this road (a street-running tram line), on the side of
        /// each direction of travel: forward is the right-hand side going from start to end.
        /// </summary>
        public RoadTramTracks TramTracks { get; internal set; }

        /// <summary>Identity of the start position; equal identities are one junction.</summary>
        public string StartEndpoint { get; internal set; }

        public string EndEndpoint { get; internal set; }

        public RoadPoint Start { get; internal set; }
        public RoadPoint Control1 { get; internal set; }
        public RoadPoint Control2 { get; internal set; }
        public RoadPoint End { get; internal set; }

        // The cubic's coordinates are immutable. Grade, shape and clearance checks reuse its length.
        internal double FittedLengthMetres { get; set; } = double.NaN;

        internal RoadSubmission CopyGeometry() => (RoadSubmission)MemberwiseClone();

        /// <summary>
        /// Why the pre-check expects the game to refuse this road for a reason forced placement
        /// covers (overlap, steep slope, tight curve), or null when it is expected to build. The
        /// pre-check predicts none of these yet: it checks lengths only, and a road too short for
        /// CS2 is left out instead (never forced), so this is null on every submission today.
        /// </summary>
        public string? PredictedRefusal { get; }

        /// <summary>
        /// What the Mod hands to the game a second time if the game refuses this piece: the same
        /// curve cut into consecutive shorter parts (from <see cref="StartEndpoint"/> to
        /// <see cref="EndEndpoint"/>, meeting at new endpoints with bit-identical positions), so a
        /// second refusal costs one short part instead of the whole piece. Empty for a piece too
        /// short to cut: the piece itself is then handed over again. Each part is handed over once.
        /// </summary>
        public IReadOnlyList<RoadSubmission> RetryParts { get; internal set; } = Array.Empty<RoadSubmission>();

        /// <summary>
        /// The shortest this piece or part may be for the game to build it (the clean-up's minimum
        /// for its road type: doubled where an end meets another road or part). Nothing shorter is
        /// handed over, and nothing shorter is ever forced (<see cref="RoadsRetry"/>). 0 until the
        /// Roads Layer has finished planning.
        /// </summary>
        public double MinimumLengthMetres { get; internal set; }

        /// <summary>The planned piece this is a retry part of, or null for a planned piece.</summary>
        public RoadSubmission? RetryOf { get; internal set; }

        /// <summary>The planned piece this stands for: itself, or the piece it is a retry part of.</summary>
        public RoadSubmission Planned => RetryOf ?? this;

        /// <summary>
        /// 0 for a road at ground level. For a piece of a bridge, or of an approach road raised on
        /// the ramp up to one, the bridge's level (the OpenStreetMap layer, at least 1). For a piece
        /// of a tunnel, or of an approach road lowered on the ramp down to its portal, minus the
        /// tunnel's depth order (-1 just below ground, -2 under that). The Mod hands these over after
        /// every ground-level road, bridges first, then tunnels, with the elevations below.
        /// </summary>
        public int Level { get; internal set; }

        /// <summary>
        /// Height of the road surface above the ground beneath it at <see cref="Start"/>, in metres
        /// (0 at ground level and where a bridge or tunnel meets the ground; below 0 in a tunnel or
        /// its cut). The road surface runs in a
        /// straight grade from start to end: its height is linear in the curve parameter.
        /// </summary>
        public double StartElevationMetres { get; internal set; }

        /// <summary>Height of the road surface above the ground at <see cref="End"/>, in metres.</summary>
        public double EndElevationMetres { get; internal set; }

        /// <summary>
        /// Height of the road surface at <see cref="Start"/> relative to sea level, as planned over
        /// the plan's own terrain (the ground counted as 0 without the Terrain Layer). Set on pieces
        /// with <see cref="Level"/> other than 0; 0 otherwise.
        /// </summary>
        public double StartHeightMetres { get; internal set; }

        /// <summary>Height of the road surface at <see cref="End"/> relative to sea level (see <see cref="StartHeightMetres"/>).</summary>
        public double EndHeightMetres { get; internal set; }

        /// <summary>The planned roads and water this piece passes over (a tunnel piece: under), with the heights planned there.</summary>
        public IReadOnlyList<RoadCrossing> Crossings { get; internal set; } = Array.Empty<RoadCrossing>();

        /// <summary>Road surface height relative to sea level at curve parameter t (pieces with <see cref="Level"/> other than 0).</summary>
        public double HeightAt(double t) => StartHeightMetres + (EndHeightMetres - StartHeightMetres) * t;

        /// <summary>
        /// Ticket #99: the stretch of a road not tagged as a bridge that crosses a planned creek, river or
        /// canal, planned as a short bridge on level 1 (<see cref="WaterCrossings"/>); null for every other piece.
        /// Kept by the cuts of the piece (deck pieces, retry parts).
        /// </summary>
        public WaterCrossing? UnmappedCrossing { get; internal set; }

        public override string ToString() => PieceId + " " + Start + " -> " + End + " " + PrefabId + (Level != 0 ? " level " + Level + " elevation " + StartElevationMetres.ToString("0.0", CultureInfo.InvariantCulture) + "-" + EndElevationMetres.ToString("0.0", CultureInfo.InvariantCulture) + " m" : string.Empty);
    }

    /// <summary>
    /// A place where a bridge piece passes over a planned road or planned water, or a tunnel piece
    /// under one, with the heights planned there.
    /// </summary>
    public sealed class RoadCrossing
    {
        public RoadCrossing(string beneath, string beneathFeature, double x, double z, double deckHeightMetres, double beneathHeightMetres)
        {
            Beneath = beneath ?? throw new ArgumentNullException(nameof(beneath));
            BeneathFeature = beneathFeature ?? string.Empty;
            X = x; Z = z; DeckHeightMetres = deckHeightMetres; BeneathHeightMetres = beneathHeightMetres;
        }

        /// <summary>The piece id of the road beneath, or <see cref="Water"/>.</summary>
        public string Beneath { get; }

        /// <summary>The road beneath's report entry, or the water's.</summary>
        public string BeneathFeature { get; }

        public const string Water = "water";

        public double X { get; }
        public double Z { get; }

        /// <summary>The bridge's (tunnel's) road surface there, relative to sea level.</summary>
        public double DeckHeightMetres { get; }

        /// <summary>The road surface or water surface beneath (above a tunnel), relative to sea level.</summary>
        public double BeneathHeightMetres { get; }

        /// <summary>The vertical distance between the two road surfaces (or the road and the water surface).</summary>
        public double ClearanceMetres => Math.Abs(DeckHeightMetres - BeneathHeightMetres);
    }

    /// <summary>A road the game refused to build, with the game's reason.</summary>
    public sealed class RoadRefusal
    {
        public RoadRefusal(RoadSubmission submission, string reason)
        {
            Submission = submission ?? throw new ArgumentNullException(nameof(submission));
            Reason = string.IsNullOrWhiteSpace(reason) ? "the game refused to build it" : reason;
        }

        public RoadSubmission Submission { get; }
        public string Reason { get; }
    }

    /// <summary>
    /// A planned piece or retry part the game built only because a placement error was switched
    /// off for it, with the reason the report gives.
    /// </summary>
    /// <summary>Tram tracks on a road, by direction of travel along the road's curve.</summary>
    [Flags]
    public enum RoadTramTracks
    {
        None = 0,
        Forward = 1,
        Backward = 2,
        Both = Forward | Backward
    }

    public sealed class RoadForcing
    {
        public RoadForcing(RoadSubmission submission, string reason, int? shapeRepairAttempts = null, bool onNeighbour = false)
        {
            Submission = submission ?? throw new ArgumentNullException(nameof(submission));
            Reason = string.IsNullOrWhiteSpace(reason) ? "placed although the game would normally refuse it" : reason;
            ShapeRepairAttempts = shapeRepairAttempts;
            OnNeighbour = onNeighbour;
        }

        public RoadSubmission Submission { get; }
        public string Reason { get; }
        public int? ShapeRepairAttempts { get; }
        public bool OnNeighbour { get; }
    }

    public static class RoadsReport
    {
        /// <summary>
        /// The reason of a part built after its strict preview flagged an invalid shape.
        /// </summary>
        public const string ForcedShapeReason = "built although the game flagged its outline as folding back on itself";

        /// <summary>
        /// The reason of a part built after its strict preview flagged water.
        /// </summary>
        public const string ForcedWaterReason = "built although the game found water over part of it (the water spreads past the planned shore there)";

        /// <summary>Why a stretch of a road was left out beyond the edge of the playable area.</summary>
        public const string MapEdgeReason = "lies beyond the edge of the map (cut at the map edge)";

        /// <summary>Why a ground-level stretch was left out in the sea below sea level (a pier or causeway).</summary>
        public const string SeaReason = "runs through the sea below sea level and is not marked as a bridge";

        /// <summary>Start of the note on a raised road stacked over another with too little height between them.</summary>
        public const string StackedNote = "stacked";

        /// <summary>
        /// The reason of a part built after its strict preview flagged insufficient clearance.
        /// </summary>
        public const string ForcedClearanceReason = "built although the game found too little clearance over a road beneath it";

        /// <summary>In the report reason of a raised road merged with a raised carriageway beside it (ticket #90).</summary>
        public const string RaisedMergedMarker = "raised carriageway beside it";

        /// <summary>Piece ids of merged raised stretches start with this: "raised-merge:&lt;n&gt;:..." (ticket #90).</summary>
        public const string RaisedPiecePrefix = "raised-merge:";

        /// <summary>
        /// The report after the Mod handed the roads to the game, given the roads it refused: a
        /// source road the game refused entirely is skipped with the game's reason; one with a
        /// piece the pre-check predicted to be refused that was built anyway (placement errors
        /// switched off) is forced, with the pre-check's reason; one refused in part is otherwise
        /// approximated, naming the reason. Each refusal's reason is a whole sentence from the Mod
        /// (for example "the game refused it: tight curve") and is shown as it is.
        /// </summary>
        /// <remarks>
        /// A refusal may name a planned piece (refused whole) or one of its retry parts. A planned
        /// piece is not built when it was refused whole or every one of its retry parts was; it is
        /// built in part when only some of its parts were refused.
        /// <para>A road with a piece or part in <paramref name="forced"/> (built with a placement error
        /// switched off, for example the second pass's invalid shape) is forced, with that reason and
        /// how many of its pieces it concerns; any refused pieces are named as well.</para>
        /// </remarks>
        public static ImportReport WithRoadsRefused(this ImportReport report, RoadsPlan plan, IEnumerable<RoadRefusal> refusals,
            IEnumerable<RoadForcing>? forced = null, Layer of = Layer.Roads, IEnumerable<RoadAlternative>? alternatives = null)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            RoadRefusal[] all = (refusals ?? throw new ArgumentNullException(nameof(refusals))).ToArray();
            var refusedByFeature = all
                .GroupBy(r => r.Submission.Feature, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            HashSet<RoadSubmission> notBuilt = NotBuilt(all);
            var touched = new HashSet<RoadSubmission>(all.Select(r => r.Submission.Planned));
            RoadAlternative[] accepted = alternatives?.ToArray() ?? Array.Empty<RoadAlternative>();
            var replaced = new HashSet<RoadSubmission>(accepted.Select(a => a.Original));
            var alternativesByFeature = accepted.GroupBy(a => a.Original.Feature, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => "the game accepted an alternative after refusing the planned course: "
                    + string.Join("; ", g.Select(a => "a piece " + a.Change).Distinct(StringComparer.Ordinal)), StringComparer.Ordinal);
            var refusedSubmissions = new HashSet<RoadSubmission>(all.Select(r => r.Submission));
            var piecesByFeature = plan.Submissions.GroupBy(s => s.Feature, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            var forcedByFeature = plan.Submissions
                .Where(s => s.PredictedRefusal != null && !touched.Contains(s) && !replaced.Contains(s))
                .GroupBy(s => s.Feature, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => new List<string> { "placed although the game would normally refuse it: " + string.Join("; ", g.Select(s => s.PredictedRefusal!).Distinct(StringComparer.Ordinal)) },
                    StringComparer.Ordinal);
            // Built with a placement error switched off: a forcing for a part the game still refused does not count.
            foreach (IGrouping<string, RoadForcing> g in (forced ?? Enumerable.Empty<RoadForcing>())
                .Where(f => !refusedSubmissions.Contains(f.Submission)).GroupBy(f => f.Submission.Feature, StringComparer.Ordinal))
            {
                int total = piecesByFeature.TryGetValue(g.Key, out RoadSubmission[]? p) ? p.Length : g.Select(f => f.Submission.Planned).Distinct().Count();
                if (!forcedByFeature.TryGetValue(g.Key, out List<string>? list)) forcedByFeature.Add(g.Key, list = new List<string>());
                foreach (var reason in g.GroupBy(f => (f.Reason, f.OnNeighbour)))
                {
                    int pieces = reason.Select(f => f.Submission.Planned).Distinct().Count();
                    string attempts = string.Join(", ", reason.Where(f => f.ShapeRepairAttempts.HasValue).GroupBy(f => f.ShapeRepairAttempts!.Value)
                        .OrderBy(a => a.Key).Select(a => a.Count() + " after " + a.Key + " " + (a.Key == 1 ? "try" : "tries")));
                    list.Add(reason.Key.Reason + (reason.Key.OnNeighbour ? RoadsRetry.NeighbourSuffix : string.Empty)
                        + " (" + pieces.ToString(CultureInfo.InvariantCulture) + " of its " + total.ToString(CultureInfo.InvariantCulture) + " pieces)"
                        + (attempts.Length == 0 ? string.Empty : "; shape repair attempts on forced placements: " + attempts));
                }
            }
            if (refusedByFeature.Count == 0 && forcedByFeature.Count == 0 && alternativesByFeature.Count == 0) return report;
            int open = OpenEnds(plan, all);
            string? note = open == 0 ? null : open.ToString(CultureInfo.InvariantCulture)
                + " road ends were left open where the game refused the road that should continue them (each shows as a road end in the game)";

            return new ImportReport(report.Layers.Select(layer =>
            {
                if (layer.Layer != of) return layer;
                List<ReportEntry> entries = layer.Entries.Select(PlacementOutcome).ToList();
                if (of == Layer.Roads) Tunnels.ReportOmissions(plan, entries);
                return new LayerReport(of, entries, note == null ? layer.Notes : layer.Notes.Append(note));
            }));

            ReportEntry PlacementOutcome(ReportEntry entry)
            {
                if (entry.Outcome == Outcome.Skipped) return entry;
                alternativesByFeature.TryGetValue(entry.Feature, out string? alternative);
                string earlier = entry.Reason.Length > 0 ? "; " + entry.Reason : string.Empty;
                if (alternative != null) earlier = "; " + alternative + earlier;
                string refusedNote = string.Empty;
                if (refusedByFeature.TryGetValue(entry.Feature, out RoadRefusal[]? refused))
                {
                    string reasons = string.Join("; ", refused.Select(r => r.Reason).Distinct(StringComparer.Ordinal));
                    RoadSubmission[] pieces = piecesByFeature.TryGetValue(entry.Feature, out RoadSubmission[]? p) ? p : Array.Empty<RoadSubmission>();
                    int total = pieces.Length, lost = pieces.Count(notBuilt.Contains);
                    if (total == 0 || lost >= total)
                        return new ReportEntry(Outcome.Skipped, entry.Feature, reasons);
                    var notes = new List<string>();
                    if (lost > 0) notes.Add(lost + " of its " + total + " pieces " + "were" + " not built");
                    RoadSubmission[] partly = pieces.Where(s => !notBuilt.Contains(s) && refused.Any(r => r.Submission.RetryOf == s)).ToArray();
                    if (partly.Length > 0)
                    {
                        int stretches = partly.Sum(s => s.RetryParts.Count), refusedStretches = refused.Count(r => r.Submission.RetryOf != null && partly.Contains(r.Submission.RetryOf));
                        notes.Add(partly.Length + " of its " + total + " pieces " + (partly.Length == 1 ? "was" : "were") + " built in part ("
                            + refusedStretches + " of " + stretches + " stretches not built)");
                    }
                    refusedNote = string.Join("; ", notes) + ": " + reasons;
                }
                if (forcedByFeature.TryGetValue(entry.Feature, out List<string>? forcedReasons))
                    return new ReportEntry(Outcome.Forced, entry.Feature,
                        string.Join("; ", forcedReasons) + (refusedNote.Length > 0 ? "; " + refusedNote : string.Empty) + earlier);
                if (refusedNote.Length > 0)
                    return new ReportEntry(Outcome.Approximated, entry.Feature, refusedNote + earlier);
                if (alternative != null)
                    return new ReportEntry(entry.Outcome == Outcome.Forced ? Outcome.Forced : Outcome.Approximated,
                        entry.Feature, earlier.Substring(2), entry.Count);
                return entry;
            }
        }

        /// <summary>
        /// The planned pieces the game did not build at all: refused whole, or every one of their
        /// retry parts refused.
        /// </summary>
        public static HashSet<RoadSubmission> NotBuilt(IEnumerable<RoadRefusal> refusals)
        {
            var result = new HashSet<RoadSubmission>();
            foreach (IGrouping<RoadSubmission, RoadSubmission> g in (refusals ?? throw new ArgumentNullException(nameof(refusals))).Select(r => r.Submission).GroupBy(s => s.Planned))
            {
                RoadSubmission planned = g.Key;
                if (g.Contains(planned) || (planned.RetryParts.Count > 0 && planned.RetryParts.All(new HashSet<RoadSubmission>(g).Contains))) result.Add(planned);
            }
            return result;
        }

        /// <summary>
        /// How many road ends the refusals left open: endpoints where the plan joins two or more
        /// roads (or two retry parts of one) and exactly one of them was built. Each is a road that
        /// stops where it should carry on, which the game marks as a road end.
        /// </summary>
        public static int OpenEnds(RoadsPlan plan, IEnumerable<RoadRefusal> refusals)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            var refused = new HashSet<RoadSubmission>((refusals ?? throw new ArgumentNullException(nameof(refusals))).Select(r => r.Submission));
            var planned = new Dictionary<string, int>(StringComparer.Ordinal);
            var built = new Dictionary<string, int>(StringComparer.Ordinal);
            void Add(Dictionary<string, int> d, string id) => d[id] = d.TryGetValue(id, out int n) ? n + 1 : 1;
            foreach (RoadSubmission s in plan.Submissions)
            {
                bool whole = refused.Contains(s);
                if (!whole && s.RetryParts.Any(refused.Contains))
                {
                    // Handed over again as parts: the parts tell what was built, and they meet at joints of their own.
                    foreach (RoadSubmission p in s.RetryParts)
                    {
                        Add(planned, p.StartEndpoint); Add(planned, p.EndEndpoint);
                        if (!refused.Contains(p)) { Add(built, p.StartEndpoint); Add(built, p.EndEndpoint); }
                    }
                    continue;
                }
                Add(planned, s.StartEndpoint); Add(planned, s.EndEndpoint);
                if (!whole) { Add(built, s.StartEndpoint); Add(built, s.EndEndpoint); }
            }
            return planned.Count(p => p.Value >= 2 && built.TryGetValue(p.Key, out int b) && b == 1);
        }
    }
}
