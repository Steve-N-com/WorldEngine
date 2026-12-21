using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Local clean-up and pre-check of the Roads Layer, between "split at junctions" and "emit
    /// submissions". Every rule looks at one road piece and its neighbours, once, in a single pass;
    /// nothing replans the network and nothing is retried.
    /// </summary>
    /// <remarks>
    /// Minimum length of a road piece (after CS2-NetworkTools Utils/EdgeUtils.cs, MIT): the largest
    /// of half the road width, the type's minimum edge length and <see cref="MinimumEdgeLengthFloorMeters"/>,
    /// plus 0.16 m, doubled when an end meets another road.
    /// </remarks>
    internal static partial class RoadsCleanup
    {
        /// <summary>
        /// The physical floor of a road's minimum edge length, whatever the catalogue says. The
        /// game's own value (NetGeometryData.m_EdgeLengthRange.min) is 0 for every ordinary road in
        /// 1.6.4f1 (only fixed-segment bridges set it, Game.Prefabs.NetInitializeSystem), so its
        /// "too short" error never fires for them; a shorter road still fails as an invalid shape.
        /// A catalogue value of 0 or unknown therefore means this floor. Doubled at a junction it
        /// gives 16.32 m, about the 16 m the old pipeline found to be CS2's practical floor.
        /// </summary>
        public const double MinimumEdgeLengthFloorMeters = 8d;

        private const double LengthBufferMeters = 0.16d;

        /// <summary>The arm limit for overlapping footprints, highway approaches and divided crossings.</summary>
        public const int MaximumClusterArms = 6;

        /// <summary>Opposite carriageways closer than this share of their road's width overlap beyond their sidewalks.</summary>
        public const double CarriagewayOverlap = 0.75d;

        /// <summary>Ticket-126: arms of one junction closer in direction than this lie on each other (see Network.ParallelArms).</summary>
        public const double ParallelArmDegrees = 5d;

        /// <summary>Ticket-126: a service road left out beside another arm must be replaced by a route at most twice its length plus this.</summary>
        public const double AlongsideDetourMeters = 60d;

        /// <summary>Ticket-126: a dead-end service road left out beside another arm lies within both half widths plus this of it all along.</summary>
        public const double LyingMarginMeters = 2d;

        /// <summary>The shortest piece of this road type the game builds with other roads at both ends.</summary>
        public static double ConnectedMinimumMeters(RoadType type) =>
            2d * (Math.Max(type.WidthMeters / 2d, Math.Max(MinimumEdgeLengthFloorMeters, type.MinimumEdgeLengthMeters ?? 0d)) + LengthBufferMeters);

        /// <summary>
        /// Pieces of interchanges and stacked roads (ticket #78): bridges and tunnels (their own
        /// level, planned by <see cref="Bridges"/>) and motorway or trunk ramps. The junction merging
        /// made for ground streets never moves their ends: moved ends bent ramps into S-bends where
        /// they meet the deck or the street they come down to.
        /// </summary>
        internal static bool IsInterchange(CarriagewayFacts facts) => facts.Grade || (facts.Link && facts.Class <= RoadClass.Trunk);

        // A road end moved less than this is not worth a report note.
        private const double MovedToleranceMeters = 0.1d;

        /// <summary>
        /// Distinct OpenStreetMap nodes at exactly the same position become one node (the lowest id),
        /// so roads drawn through either of them meet in one junction. Returns the ways with their
        /// node lists rewritten, and the ids of ways left with fewer than two positions.
        /// </summary>
        public static (TransportNode[] Nodes, TransportWay[] Ways, long[] Collapsed) MergeCoincidentNodes(
            IEnumerable<TransportNode> nodes, IEnumerable<TransportWay> ways, Func<IEnumerable<long>, bool>? keepApart = null)
        {
            var canonical = new Dictionary<long, long>();
            var kept = new List<TransportNode>();
            foreach (var group in nodes.GroupBy(n => (n.Coordinate.LatitudeDegrees, n.Coordinate.LongitudeDegrees)))
            {
                if (keepApart != null && group.Skip(1).Any() && keepApart(group.Select(n => n.OsmNodeId)))
                {
                    foreach (TransportNode n in group)
                    {
                        kept.Add(n);
                        canonical[n.OsmNodeId] = n.OsmNodeId;
                    }
                    continue;
                }
                TransportNode first = group.OrderBy(n => n.OsmNodeId).First();
                kept.Add(first);
                foreach (TransportNode n in group) canonical[n.OsmNodeId] = first.OsmNodeId;
            }

            var result = new List<TransportWay>();
            var collapsed = new List<long>();
            foreach (TransportWay way in ways)
            {
                var ids = new List<long>(way.OrderedNodeIds.Count);
                foreach (long id in way.OrderedNodeIds)
                {
                    long c = canonical.TryGetValue(id, out long mapped) ? mapped : id;
                    if (ids.Count == 0 || ids[ids.Count - 1] != c) ids.Add(c);
                }
                if (ids.Distinct().Count() < 2) { collapsed.Add(way.OsmWayId); continue; }
                result.Add(ids.SequenceEqual(way.OrderedNodeIds) ? way : new TransportWay(way.OsmWayId, ids, way.Tags));
            }
            return (kept.ToArray(), result.ToArray(), collapsed.ToArray());
        }

        /// <summary>
        /// Cleans up the planned road pieces (in submission order, each with its road-type choice)
        /// and returns the plan. Report entries of affected roads are updated in place. Merges are
        /// not source features, so they are counted on the plan and named in the reasons of the
        /// roads involved.
        /// </summary>
        public static RoadsPlan Run(IReadOnlyList<(RoadSubmission Road, RoadTypeChoice Choice)> pieces, RoadCatalogue catalogue,
            List<ReportEntry> report, IProgress<string>? progress, IReadOnlyDictionary<string, CarriagewayFacts>? carriageways = null, bool leaveOutAlongside = false,
            List<ShortDeadEnds.Candidate>? deadEnds = null,
            (int Merged, int Left, IReadOnlyDictionary<string, RoadPoint[]> Origins, HashSet<string> KeepCarriageways)? surfaceBlocks = null,
            HashSet<string>? restrictedJunctions = null, HashSet<string>? viaWays = null, HighwayFallback? fallback = null,
            IReadOnlyDictionary<string, double>? widthsWithoutLaneFill = null)
        {
            // Turn channels at junction corners first: the junction then shows its real arms.
            pieces = TurnChannels.Absorb(pieces, carriageways, report, out int channels, restrictedJunctions, viaWays);
            progress?.Report("Roads: left " + channels.ToString(CultureInfo.InvariantCulture) + " turn channels at junction corners to their junctions");
            // Divided roads next: their cross-links would otherwise look like junctions too close together.
            DividedRoads.Result divided = DividedRoads.Merge(pieces, carriageways, catalogue, report,
                restrictedJunctions: restrictedJunctions, viaWays: viaWays, keepCarriageways: surfaceBlocks?.KeepCarriageways,
                junctionOrigins: surfaceBlocks?.Origins, fallback: fallback);
            pieces = divided.Pieces;
            progress?.Report("Roads: merged " + divided.Merged.ToString(CultureInfo.InvariantCulture) + " divided road stretches into two-way roads, left "
                + divided.Left.ToString(CultureInfo.InvariantCulture) + " pairs of carriageways as one-way roads"
                + (divided.Left == 0 ? string.Empty : " (" + string.Join(", ", divided.LeftBecause.Select(x => x.Key + ": " + x.Value.ToString(CultureInfo.InvariantCulture))) + ")"));
            // Raised carriageways too close to build both become one deck there (ticket #90).
            DividedRoads.Result raised = DividedRoads.MergeRaised(pieces, carriageways, catalogue, report, fallback);
            pieces = raised.Pieces;
            progress?.Report("Roads: merged " + raised.Merged.ToString(CultureInfo.InvariantCulture) + " stretches of raised carriageways too close to build both into one deck, left "
                + raised.Left.ToString(CultureInfo.InvariantCulture) + " pairs"
                + (raised.Left == 0 ? string.Empty : " (" + string.Join(", ", raised.LeftBecause.Select(x => x.Key + ": " + x.Value.ToString(CultureInfo.InvariantCulture))) + ")"));
            var network = new Network(pieces, catalogue, carriageways, divided.JunctionOrigins, restrictedJunctions, viaWays, fallback, widthsWithoutLaneFill)
            { LeaveOutAlongside = leaveOutAlongside };
            int merges = network.MergeCloseJunctions();
            (int absorbed, int mergedAfterJoining) = network.AbsorbShortPieces();
            merges += mergedAfterJoining;
            merges += network.ShapeHighwayJoins(restrictedJunctions, viaWays);
            network.SpaceShortApproachGroups();
            // Bends first: easing a bend shortens the piece, which the length check then sees.
            (int eased, int narrowerForBends, int tooTight) = network.PreCheckBends();
            // Pieces lying on each other once the bends are eased (their lengths are final then).
            int stacked = network.JoinStackedPieces();
            int narrowerCarriageways = network.PreCheckCarriageways();
            (int skipped, int narrower, int tooShort) = network.PreCheck(deadEnds);
            narrower += narrowerForBends + narrowerCarriageways;
            if (RelieveContacts)
            {
                (int joined, int cutBack, int minorLeftOut) = network.RelieveContacts();
                progress?.Report("Roads: of road surfaces running into a road they do not join, joined " + joined.ToString(CultureInfo.InvariantCulture)
                    + " loose ends to that road's junction, cut back " + cutBack.ToString(CultureInfo.InvariantCulture) + " loose ends, left out "
                    + minorLeftOut.ToString(CultureInfo.InvariantCulture) + " service roads and short loose ends");
            }
            if (MergeTouching)
            {
                int touching = network.MergeTouchingJunctions();
                merges += touching;
                progress?.Report("Roads: merged " + touching.ToString(CultureInfo.InvariantCulture) + " pairs of junctions whose roads' surfaces ran into each other");
            }

            if (catalogue.MedianTrialWays.Count != 0) network.FitMedianCrossings();
            network.UpdateReport(report);
            progress?.Report("Roads: clean-up merged " + merges.ToString(CultureInfo.InvariantCulture) + " junctions, absorbed "
                + absorbed.ToString(CultureInfo.InvariantCulture) + " short pieces, left out " + network.LeftOutAlongside.ToString(CultureInfo.InvariantCulture)
                + " service roads that would have left a merged junction alongside another road, joined " + stacked.ToString(CultureInfo.InvariantCulture)
                + " pairs of pieces lying on each other between the same two junctions, set aside " + skipped.ToString(CultureInfo.InvariantCulture)
                + " short dead ends, chose a narrower type for " + narrower.ToString(CultureInfo.InvariantCulture) + " pieces, lengthened "
                + network.Lengthened.ToString(CultureInfo.InvariantCulture) + " short pieces along the road they continue, kept "
                + network.Connected.ToString(CultureInfo.InvariantCulture) + " pieces too short for any road type connected by merging their ends into one junction (largest end move "
                + Metres(network.LargestConnectedMove) + "; largest end move onto any merged junction " + Metres(network.LargestEndMove) + "), left out "
                + tooShort.ToString(CultureInfo.InvariantCulture) + " pieces between junctions too short for any road type, eased "
                + eased.ToString(CultureInfo.InvariantCulture) + " and left out " + tooTight.ToString(CultureInfo.InvariantCulture) + " pieces bending tighter than their road is wide"
                + "; no road is predicted to need forcing (overlap, slope and curve refusals are not predicted yet)");
            return new RoadsPlan(network.Submissions(), merges, divided.Merged + (surfaceBlocks?.Merged ?? 0), divided.Left + (surfaceBlocks?.Left ?? 0))
            {
                HighwayMergeReasons = divided.HighwayMergeReasons.Concat(raised.HighwayMergeReasons).ToArray(),
                HighwayJunctionsRetained = network.HighwayJunctionsRetained,
                TunnelCarriers = network.TunnelCarriers
            };
        }

        /// <summary>
        /// Diagnostic only (issue #81): when set, the junction merge records per piece id why a piece
        /// shorter than its two junctions' footprint was not merged away. Null in an Import.
        /// </summary>
        internal static Dictionary<string, string>? MergeRefusals;

        /// <summary>
        /// Issue #81, under trial: whether <see cref="Network.MergeTouchingJunctions"/> runs. Off until
        /// its effect is measured in the game; the contacts diagnostic switches it on.
        /// </summary>
        internal static bool MergeTouching;

        /// <summary>Issue #81: whether <see cref="Network.RelieveContacts"/> runs (loose ends first, then minor roads).</summary>
        internal static bool RelieveContacts
        {
            // Read at each clean-up: the Mod sets the variable from experiments.txt (contacts=relieve) when an Import starts.
            get => _relieveContacts ?? Environment.GetEnvironmentVariable("WORLDENGINE_RELIEVE_CONTACTS") == "1";
            set => _relieveContacts = value;
        }
        private static bool? _relieveContacts;

        private sealed class Piece
        {
            public Piece(int order, RoadSubmission road, RoadTypeChoice choice, RoadType type)
            {
                Order = order; Road = road; Choice = choice; Type = type;
                StartId = road.StartEndpoint; EndId = road.EndEndpoint;
                A = road.Start; B = road.Control1; C = road.Control2; D = road.End;
                Length = CurveLength(A, B, C, D);
            }

            public int Order { get; }
            public RoadSubmission Road { get; }
            public RoadTypeChoice Choice { get; set; }
            public RoadType Type { get; set; }
            public string StartId { get; set; }
            public string EndId { get; set; }
            public RoadPoint A { get; set; }
            public RoadPoint B { get; set; }
            public RoadPoint C { get; set; }
            public RoadPoint D { get; set; }
            public double Length { get; private set; }
            public bool Removed { get; set; }
            /// <summary>A bridge or tunnel piece, or a motorway or trunk ramp: its ends stay where they are mapped.</summary>
            public bool Interchange { get; set; }

            public void Measure() => Length = CurveLength(A, B, C, D);

            // Moves one end to a new position; the neighbouring control point moves with it so the
            // road keeps its direction there.
            public void MoveEnd(string nodeId, RoadPoint to)
            {
                if (StartId == nodeId)
                {
                    B = new RoadPoint(B.X + to.X - A.X, B.Z + to.Z - A.Z);
                    A = to;
                }
                if (EndId == nodeId)
                {
                    C = new RoadPoint(C.X + to.X - D.X, C.Z + to.Z - D.Z);
                    D = to;
                }
                Measure();
            }
        }

        private sealed class Node
        {
            public Node(string id, RoadPoint position) { Id = id; Position = position; }
            public string Id { get; }
            public RoadPoint Position { get; set; }
            public bool Generalised { get; set; }
            public List<RoadPoint> PreviousPositions { get; } = new List<RoadPoint>();
            public List<Piece> Pieces { get; } = new List<Piece>();
            public int Degree => Pieces.Count;
            // Boundary nodes stay on the map edge, where the road leaves the map.
            public bool OnBoundary => Id.IndexOf(":boundary:", StringComparison.Ordinal) >= 0;
        }

        private sealed partial class Network
        {
            private readonly List<Piece> _pieces = new List<Piece>();
            private readonly Dictionary<string, Node> _nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
            private readonly Dictionary<string, List<string>> _notes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            // Roads with a piece built as part of a neighbouring road: on the map even with no piece of their own.
            private readonly HashSet<string> _builtByNeighbour = new HashSet<string>(StringComparer.Ordinal);
            public List<(string Tunnel, string Carrier)> TunnelCarriers { get; } = new List<(string, string)>();
            private readonly RoadCatalogue _catalogue;
            private readonly IReadOnlyDictionary<string, CarriagewayFacts>? _carriageways;
            private readonly IReadOnlyDictionary<string, RoadPoint[]>? _streetOrigins;
            private readonly HashSet<string>? _restrictedJunctions, _viaWays;
            private readonly HighwayFallback? _fallback;
            private readonly IReadOnlyDictionary<string, double>? _widthsWithoutLaneFill;
            internal int HighwayJunctionsRetained { get; private set; }

            public Network(IReadOnlyList<(RoadSubmission Road, RoadTypeChoice Choice)> pieces, RoadCatalogue catalogue, IReadOnlyDictionary<string, CarriagewayFacts>? carriageways = null,
                IReadOnlyDictionary<string, RoadPoint[]>? streetOrigins = null, HashSet<string>? restrictedJunctions = null, HashSet<string>? viaWays = null,
                HighwayFallback? fallback = null, IReadOnlyDictionary<string, double>? widthsWithoutLaneFill = null)
            {
                _catalogue = catalogue;
                _carriageways = carriageways;
                _streetOrigins = streetOrigins;
                _restrictedJunctions = restrictedJunctions;
                _viaWays = viaWays;
                _fallback = fallback;
                _widthsWithoutLaneFill = widthsWithoutLaneFill;
                for (int i = 0; i < pieces.Count; i++)
                {
                    var (road, choice) = pieces[i];
                    if (carriageways != null && carriageways.TryGetValue(road.SourceId, out var facts) && facts.Highway)
                        choice = new RoadTypeChoice(choice.Best, choice.NarrowerAlternatives.Where(t => Highways.AllowsType(facts, t)));
                    var piece = new Piece(i, road, choice, choice.Best);
                    piece.Interchange = carriageways != null && carriageways.TryGetValue(piece.Road.SourceId, out CarriagewayFacts? f)
                        && (f.Highway || IsInterchange(f));
                    _pieces.Add(piece);
                    Node start = NodeAt(piece.StartId, piece.A), end = NodeAt(piece.EndId, piece.D);
                    start.Pieces.Add(piece);
                    end.Pieces.Add(piece);
                    if (SurfaceStreets.IsBlock(piece.Road)) start.Generalised = end.Generalised = true;
                }
            }

            private Node NodeAt(string id, RoadPoint position)
            {
                if (!_nodes.TryGetValue(id, out Node? node))
                {
                    _nodes.Add(id, node = new Node(id, position));
                    if (_streetOrigins != null && _streetOrigins.TryGetValue(id, out RoadPoint[] original))
                        node.PreviousPositions.AddRange(original);
                }
                return node;
            }

            private bool HasSurfaceBlocks => _streetOrigins != null;

            private double Base(RoadType type)
            {
                double minEdge = Math.Max(MinimumEdgeLengthFloorMeters, type.MinimumEdgeLengthMeters ?? 0d);
                return Math.Max(type.WidthMeters / 2d, minEdge) + LengthBufferMeters;
            }

            private double Minimum(Piece piece, RoadType type)
            {
                bool connected = _nodes[piece.StartId].Degree > 1 || _nodes[piece.EndId].Degree > 1;
                return Base(type) * (connected ? 2d : 1d);
            }

            private RoadType Narrowest(Piece piece) =>
                piece.Choice.NarrowerAlternatives.Count == 0 ? piece.Choice.Best : piece.Choice.NarrowerAlternatives[piece.Choice.NarrowerAlternatives.Count - 1];

            private IEnumerable<Piece> ShortestFirst() => _pieces.OrderBy(p => p.Length).ThenBy(p => p.Order).ToArray();

            private void Note(Piece piece, string reason)
            {
                if (!_notes.TryGetValue(piece.Road.Feature, out List<string>? list)) _notes.Add(piece.Road.Feature, list = new List<string>());
                if (!list.Contains(reason)) list.Add(reason);
            }

            private void Remove(Piece piece)
            {
                piece.Removed = true;
                _nodes[piece.StartId].Pieces.Remove(piece);
                _nodes[piece.EndId].Pieces.Remove(piece);
            }

            /// <summary>
            /// A piece between two junctions that is shorter than even its narrowest road type
            /// allows is dropped and its two junctions become one. The merged junction stays where
            /// the busier of the two was (or on the map edge), or halfway between equal ones.
            /// </summary>
            public int MergeCloseJunctions() => MergeFrom(ShortestFirst());

            // Shortest first; a merge moves the roads at the merged junction, so those are looked
            // at again straight away. Every merge removes a junction, so this ends.
            private int MergeFrom(IEnumerable<Piece> pieces)
            {
                int merges = 0;
                var pending = new Stack<Piece>(pieces.Reverse());
                while (pending.Count > 0)
                {
                    Piece piece = pending.Pop();
                    if (piece.Removed || piece.StartId == piece.EndId) continue;
                    Node a = _nodes[piece.StartId], b = _nodes[piece.EndId];
                    bool tooShort = piece.Length < Minimum(piece, Narrowest(piece));
                    if (MergeRefusals != null) CountRefusal(piece, a, b, tooShort);
                    if (a.Degree < 3 || b.Degree < 3 || (a.OnBoundary && b.OnBoundary)) continue;
                    if (!tooShort && !WithinFootprint(piece, a, b)) continue;
                    // A marginally short cross street must not pinch both carriageways
                    // into one node here and let them spring apart again on the next block.
                    if (tooShort && CrossesDividedRoad(piece, a, b) && SpansMedian(piece, a, b)
                        && FitShortConnector(piece, a, b, keepLaneCapacity: true, balance: true))
                    {
                        Note(piece, "its short median crossing was lengthened equally at both ends to keep the carriageways separate");
                        foreach (Piece other in a.Pieces.Concat(b.Pieces).Distinct()) pending.Push(other);
                        continue;
                    }
                    // Fit a short street that carries a restriction before it disappears
                    // along with the only buildable connector at its other end.
                    if (tooShort && !IsHighway(piece) && _viaWays?.Contains(piece.Road.SourceId) == true
                        && FitAtRampLanding(piece, a, b, preserveVia: true))
                    {
                        Note(piece, "its approach was lengthened within 10 m so the mapped via way remains connected");
                        foreach (Piece other in a.Pieces.Concat(b.Pieces).Distinct()) pending.Push(other);
                        continue;
                    }
                    // Ramp and deck ends stay where they are mapped: a junction carrying one is merged
                    // only when the piece between is too short to build, and it stays at that end.
                    bool fixedA = a.Pieces.Any(p => p.Interchange), fixedB = b.Pieces.Any(p => p.Interchange);
                    if ((fixedA || fixedB) && !tooShort) continue;
                    if (!CanMergeArms(piece, a, b) || !CanMoveTogether(piece)) continue;
                    // Ticket-126: arms that would leave the merged junction side by side.
                    if (LeaveOutParallelArms(piece))
                    {
                        pending.Push(piece);
                        continue;
                    }
                    if (LeaveOutAlongside && !tooShort && ParallelArms(piece).Any()) continue;

                    if (IsHighway(piece)) _builtByNeighbour.Add(piece.Road.Feature);
                    Node keep = MergeNodes(piece, "a " + Metres(piece.Length) + " piece between two junctions closer together than the game allows was merged into one junction");
                    merges++;
                    foreach (Piece other in keep.Pieces) pending.Push(other);
                }
                return merges;
            }

            // Diagnostic (issue #81): why a piece shorter than its two junctions' footprint was not merged away.
            // Counted each time the piece is looked at, so the last look decides: see MergeRefusals.
            private void CountRefusal(Piece piece, Node a, Node b, bool tooShort)
            {
                if (a.Pieces.Count == 0 || b.Pieces.Count == 0) return;
                double footprint = a.Pieces.Max(p => p.Type.WidthMeters) / 2d + b.Pieces.Max(p => p.Type.WidthMeters) / 2d;
                if (piece.Length >= footprint && !tooShort) { MergeRefusals!.Remove(piece.Road.PieceId); return; }
                bool fixedA = a.Pieces.Any(p => p.Interchange), fixedB = b.Pieces.Any(p => p.Interchange);
                string why = a.Degree < 3 || b.Degree < 3 ? "an end joins fewer than three roads"
                    : a.OnBoundary && b.OnBoundary ? "both ends on the map edge"
                    : !tooShort && a.Degree + b.Degree - 2 > MaximumClusterArms ? "the merged junction would have too many arms"
                    : !tooShort && CrossesDividedRoad(piece, a, b) ? "it crosses a divided road"
                    : (fixedA || fixedB) && !tooShort ? "an end holds a ramp, bridge or tunnel end"
                    : !CanMergeArms(piece, a, b) ? "crowded connector or a new mainline join"
                    : !CanMoveTogetherSeparately(piece) ? "an end would move too far, or highway rules"
                    : LeaveOutAlongside && !tooShort && ParallelArms(piece).Any() ? "arms would leave the junction side by side"
                    : "merged or left to a later step";
                MergeRefusals![piece.Road.PieceId] = why;
            }

            /// <summary>
            /// Drops <paramref name="piece"/> and makes its two end nodes one: the node on the map edge,
            /// else the one holding a ramp or deck end, else the busier one stays where it is (equal ones
            /// meet halfway). Every other road at the dropped node keeps its connection, its end moved onto
            /// the kept node (noted with the distance). Returns the kept node.
            /// </summary>
            private (Node Keep, Node Drop, RoadPoint At) MergePosition(Piece piece, bool legacy = false)
            {
                Node a = _nodes[piece.StartId], b = _nodes[piece.EndId];
                bool Fixed(Piece p) => legacy ? Facts(p) is { } f && IsInterchange(f) : p.Interchange;
                bool fixedA = a.Pieces.Any(Fixed), fixedB = b.Pieces.Any(Fixed);
                bool highwayA = !legacy && a.Pieces.Any(p => IsHighway(p) && !IsRamp(p));
                bool highwayB = !legacy && b.Pieces.Any(p => IsHighway(p) && !IsRamp(p));
                Node keep, drop;
                RoadPoint at;
                if (a.OnBoundary || b.OnBoundary) { keep = a.OnBoundary ? a : b; drop = keep == a ? b : a; at = keep.Position; }
                else if (highwayA != highwayB) { keep = highwayA ? a : b; drop = keep == a ? b : a; at = keep.Position; }
                else if (fixedA != fixedB) { keep = fixedA ? a : b; drop = keep == a ? b : a; at = keep.Position; }
                else if (a.Degree != b.Degree && (legacy || !(IsRamp(piece) && CanShareApproachJunction(piece, a, b)))) { keep = a.Degree > b.Degree ? a : b; drop = keep == a ? b : a; at = keep.Position; }
                else
                {
                    keep = string.CompareOrdinal(a.Id, b.Id) <= 0 ? a : b; drop = keep == a ? b : a;
                    at = new RoadPoint((a.Position.X + b.Position.X) / 2d, (a.Position.Z + b.Position.Z) / 2d);
                }

                if ((keep.Generalised || drop.Generalised) && !keep.OnBoundary && !drop.OnBoundary && !fixedA && !fixedB
                    && (!WithinStreetMove(keep, at) || !WithinStreetMove(drop, at)))
                {
                    // When the busier end is beyond the cap, try sharing the move between both ends.
                    var mid = new RoadPoint((a.Position.X + b.Position.X) / 2, (a.Position.Z + b.Position.Z) / 2);
                    if (WithinStreetMove(keep, mid) && WithinStreetMove(drop, mid)) at = mid;
                }
                return (keep, drop, at);
            }

            private bool CanMoveTogether(Piece piece)
            {
                bool separate = CanMoveTogetherSeparately(piece);
                if (!separate && !TryLegacyJoin(piece, out _, out _)) return false;
                if (!IsShortAsymmetricStreet(piece)) return true;

                // A short piece must not push nearby arms past their mapped movement limit.
                var (keep, drop, at) = MergePosition(piece, legacy: !separate);
                return FitsMovedArms(piece, keep, at, includeSourceEnd: true)
                    && FitsMovedArms(piece, drop, at, includeSourceEnd: true);
            }

            // Highway approaches need both ends to fit their ramp arms. At a divided surface crossing,
            // parallel links belong to one intersection; a single connector separates the directional nodes.
            private bool CrowdedSurfaceConnector(Piece connector, Node a, Node b) =>
                a.Degree + b.Degree - 2 > MaximumClusterArms
                && (a.Pieces.Concat(b.Pieces).Any(p => IsHighway(p))
                    || !a.Pieces.Any(p => p != connector && (p.StartId == b.Id || p.EndId == b.Id))
                        && CrossesDividedRoad(connector, a, b));

            private static bool CrossesDividedRoad(Piece connector, Node a, Node b) =>
                a.Pieces.Any(p => p != connector && p.Type.OneWay && p.Road.Name.Length != 0 && p.Road.Name != connector.Road.Name
                    && b.Pieces.Any(q => q != connector && q.Type.OneWay && q.Road.Name == p.Road.Name));

            private bool SpansMedian(Piece link, Node a, Node b)
            {
                // Only a through carriageway on each side, in opposite directions.
                // Leave forks, ramps, divided highways and very narrow medians to their existing rules.
                // Grading includes every trunk road, even when the pairing pass did not
                // mark it as a divided highway (Pali Highway in Honolulu).
                if (a.Pieces.Concat(b.Pieces).Any(p => p.Interchange || Facts(p) is { Class: <= RoadClass.Trunk } or { Link: true })) return false;
                foreach (Piece p in a.Pieces)
                {
                    if (p == link || !p.Type.OneWay || p.Road.Name.Length == 0 || p.Road.Name == link.Road.Name
                        || p.StartId != a.Id || !Through(p, a)) continue;
                    foreach (Piece q in b.Pieces)
                        if (q != link && q.Type.OneWay && q.StartId == b.Id && q.Road.Name == p.Road.Name
                            && Through(q, b) && AngleDegrees(Leaving(p, a.Id), Leaving(q, b.Id)) >= 150
                            && Minimum(link, link.Type) >= (p.Type.WidthMeters + q.Type.WidthMeters) / 2)
                            return true;
                }
                return false;

                bool Through(Piece outgoing, Node node) =>
                    Math.Abs(AngleDegrees(Leaving(outgoing, node.Id), Leaving(link, node.Id)) - 90) <= 30
                    && node.Pieces.Any(r => r != link && r != outgoing && r.Type.OneWay && r.EndId == node.Id
                        && r.Road.Name == outgoing.Road.Name && AngleDegrees(Leaving(r, node.Id), Leaving(outgoing, node.Id)) >= 150);
            }

            private bool CanMergeArms(Piece connector, Node a, Node b)
            {
                if (CrowdedSurfaceConnector(connector, a, b)) return false;
                return !NewMainlineJoin(a, b) && !NewMainlineJoin(b, a);

                bool Mainline(Piece p) => p != connector && !IsRamp(p) && Facts(p)?.Class == RoadClass.Motorway;
                bool Street(Piece p) => p != connector && !IsHighway(p);
                bool NewMainlineJoin(Node mainline, Node street) => mainline.Pieces.Any(Mainline) && street.Pieces.Any(Street);
            }

            private bool TryLegacyJoin(Piece piece, out HighwayMerge? candidate, out string? reason)
            {
                candidate = null; reason = null;
                if (_fallback == null) return false;
                Node a = _nodes[piece.StartId], b = _nodes[piece.EndId];
                if (a.OnBoundary || b.OnBoundary || piece.Length >= Minimum(piece, Narrowest(piece))
                    || !a.Pieces.Any(IsHighway) && !b.Pieces.Any(IsHighway)) return false;
                var arms = a.Pieces.Concat(b.Pieces).Where(p => p != piece);
                var (keep, drop, point) = MergePosition(piece, legacy: true);
                if (!WithinMergeMove(keep, point) || !WithinMergeMove(drop, point))
                {
                    Note(piece, "its junctions stayed separate because the fallback merge would move a road end more than "
                        + Metres(StreetScores.MaximumMergeMove));
                    return false;
                }
                if (HasSurfaceBlocks && (keep.Generalised || drop.Generalised) && (!WithinStreetMove(keep, point) || !WithinStreetMove(drop, point))) return false;
                candidate = new HighwayMerge(false, new[] { piece.Road }, arms.Select(p => p.Road), a.Position, b.Position);
                return _fallback.TryUse(candidate, out reason);
            }

            private bool CanMoveTogetherSeparately(Piece piece)
            {
                Node a = _nodes[piece.StartId], b = _nodes[piece.EndId];
                bool highwayA = a.Pieces.Any(IsHighway), highwayB = b.Pieces.Any(IsHighway);
                // A street-side merge does not change which highway the ramp serves.
                bool streetAtRampEnd = !IsHighway(piece) && highwayA != highwayB
                    && !(highwayA ? a : b).Pieces.Any(p => IsHighway(p) && !IsRamp(p));
                if ((highwayA || highwayB) && (_restrictedJunctions?.Contains(a.Id) == true || _restrictedJunctions?.Contains(b.Id) == true
                    || _viaWays?.Contains(piece.Road.SourceId) == true
                    || !streetAtRampEnd && a.Pieces.Concat(b.Pieces).Any(p => _viaWays?.Contains(p.Road.SourceId) == true))) return false;
                if (highwayA && highwayB && !CanShareApproachJunction(piece, a, b)) return false;
                if ((highwayA || highwayB) && !streetAtRampEnd)
                {
                    var (fixedNode, other, point) = MergePosition(piece);
                    if (highwayA && highwayB) return WithinStreetMove(fixedNode, point) && WithinStreetMove(other, point);
                    return fixedNode.Pieces.Any(IsHighway) && point.Equals(fixedNode.Position) && WithinStreetMove(other, point);
                }
                var (keep, drop, at) = MergePosition(piece);
                if (!WithinMergeMove(keep, at) || !WithinMergeMove(drop, at)) return false;
                if (!HasSurfaceBlocks) return true;
                return (!keep.Generalised && !drop.Generalised) || (WithinStreetMove(keep, at) && WithinStreetMove(drop, at));
            }

            private bool WithinStreetMove(Node node, RoadPoint at)
            {
                return Distance(node.Position, at) <= StreetScores.MaximumEndMove
                    && node.PreviousPositions.All(old => Distance(old, at) <= StreetScores.MaximumEndMove + 1e-6);
            }

            // No end may finish more than the merge limit from where it was mapped, however many merges move it.
            private static bool WithinMergeMove(Node node, RoadPoint at)
            {
                return Distance(node.Position, at) <= StreetScores.MaximumMergeMove
                    && node.PreviousPositions.All(old => Distance(old, at) <= StreetScores.MaximumMergeMove + 1e-6);
            }

            private Node MergeNodes(Piece piece, string note, Node? stay = null)
            {
                string? reason = null;
                HighwayMerge? candidate = null;
                bool legacy = _fallback != null && stay == null && !CanMoveTogetherSeparately(piece) && TryLegacyJoin(piece, out candidate, out reason);
                if (legacy)
                {
                    _fallback!.Merges.Add(candidate!);
                    if (reason != null) HighwayJunctionsRetained++;
                }
                var (keep, drop, at) = stay == null ? MergePosition(piece, legacy)
                    : (stay, _nodes[stay.Id == piece.StartId ? piece.EndId : piece.StartId], stay.Position);
                if (HasSurfaceBlocks) keep.Generalised |= drop.Generalised;
                keep.PreviousPositions.Add(keep.Position);
                keep.PreviousPositions.Add(drop.Position);
                keep.PreviousPositions.AddRange(drop.PreviousPositions);
                Remove(piece);
                Note(piece, note);
                if (reason != null) { _builtByNeighbour.Add(piece.Road.Feature); Note(piece, reason); }
                foreach (Piece other in drop.Pieces)
                {
                    if (other.StartId == drop.Id) other.StartId = keep.Id;
                    if (other.EndId == drop.Id) other.EndId = keep.Id;
                    keep.Pieces.Add(other);
                }
                drop.Pieces.Clear();
                _nodes.Remove(drop.Id);
                keep.Position = at;
                foreach (Piece other in keep.Pieces.ToArray())
                {
                    double moved = Math.Max(other.StartId == keep.Id ? Distance(other.A, at) : 0, other.EndId == keep.Id ? Distance(other.D, at) : 0);
                    if (moved > MovedToleranceMeters)
                        Note(other, "a piece's end moved " + Metres(moved) + " onto a merged junction");
                    if (reason != null) Note(other, reason);
                    LargestEndMove = Math.Max(LargestEndMove, moved);
                    other.MoveEnd(keep.Id, at);
                    if (other.StartId == other.EndId && other.Length < Minimum(other, Narrowest(other)))
                    {
                        Remove(other);
                        Note(other, "a " + Metres(other.Length) + " piece whose two junctions were merged into one was left out");
                    }
                }
                return keep;
            }

            /// <summary>The farthest any road end was moved onto a merged junction (metres).</summary>
            public double LargestEndMove { get; private set; }

            /// <summary>Service roads left out because they ran alongside another arm of a merged junction (ticket-126).</summary>
            public int LeftOutAlongside { get; private set; }

            /// <summary>Ticket-126: whether parallel arms are avoided (<see cref="LeaveOutParallelArms"/>, and footprint merges that make them are not done).</summary>
            public bool LeaveOutAlongside { get; set; }

            // The direction a piece leaves a node in (towards its nearest control point).
            private static RoadPoint Leaving(Piece piece, string nodeId) =>
                piece.StartId == nodeId ? Direction(piece.A, piece.B, piece.C, piece.D) : Direction(piece.D, piece.C, piece.B, piece.A);

            private static double AngleDegrees(RoadPoint u, RoadPoint v) =>
                Math.Acos(Math.Max(-1d, Math.Min(1d, u.X * v.X + u.Z * v.Z))) * 180d / Math.PI;

            /// <summary>
            /// Ticket-126: the pairs of arms, one at each end of <paramref name="piece"/>, that would leave
            /// the junction merged from its two ends within <see cref="ParallelArmDegrees"/> of each other.
            /// Their outlines then overlap along their whole length and the game folds the junction
            /// (Honolulu: 264 of 663 predicted junction folds, nearly all parking rows merged into fans).
            /// Arms that would join the two ends themselves are left to the other rules.
            /// </summary>
            private IEnumerable<(Piece AtStart, Piece AtEnd)> ParallelArms(Piece piece)
            {
                if (piece.StartId == piece.EndId) yield break;
                Node a = _nodes[piece.StartId], b = _nodes[piece.EndId];
                foreach (Piece p in a.Pieces.ToArray())
                {
                    if (p == piece || p.StartId == p.EndId || p.StartId == b.Id || p.EndId == b.Id) continue;
                    RoadPoint u = Leaving(p, a.Id);
                    foreach (Piece q in b.Pieces.ToArray())
                    {
                        if (q == piece || q == p || q.StartId == q.EndId || q.StartId == a.Id || q.EndId == a.Id) continue;
                        if (AngleDegrees(u, Leaving(q, b.Id)) < ParallelArmDegrees) yield return (p, q);
                    }
                }
            }

            /// <summary>
            /// Ticket-126: before the two ends of <paramref name="piece"/> become one junction, a service road
            /// that would leave it alongside another arm (<see cref="ParallelArms"/>) is left out when it only
            /// repeats a connection: the stretch from the junction to the next junction (through plain joins)
            /// can be driven another way, in every direction it could be driven, within twice its length plus
            /// <see cref="AlongsideDetourMeters"/>. Never a public road (only highway=service), a bridge, tunnel
            /// or ramp, or a stretch ending on the map edge. A stretch ending in a dead end repeats no connection: it goes only
            /// where it lies on the arm beside it all along (both half widths plus <see cref="LyingMarginMeters"/>). Of the two, a parking aisle or
            /// driveway goes first, then the shorter stretch. Returns whether a road was left out.
            /// </summary>
            private bool LeaveOutParallelArms(Piece piece)
            {
                if (!LeaveOutAlongside) return false;
                bool any = false;
                while (true)
                {
                    List<Piece>? best = null;
                    (bool Minor, double Length, int Order) bestKey = default;
                    foreach ((Piece p, Piece q) in ParallelArms(piece))
                        foreach ((Piece arm, Piece beside, string node, string besideNode) in new[] { (p, q, piece.StartId, piece.EndId), (q, p, piece.EndId, piece.StartId) })
                        {
                            List<Piece>? chain = Redundant(arm, node, piece, beside, besideNode);
                            if (chain == null) continue;
                            var key = (Minor: chain.All(c => Facts(c)?.MinorService ?? false), Length: chain.Sum(c => c.Length), Order: arm.Order);
                            if (best == null || (key.Minor && !bestKey.Minor) || (key.Minor == bestKey.Minor && (key.Length < bestKey.Length - 1e-9
                                || (Math.Abs(key.Length - bestKey.Length) <= 1e-9 && key.Order > bestKey.Order))))
                            {
                                best = chain; bestKey = key;
                            }
                        }
                    if (best == null) return any;
                    foreach (Piece c in best)
                    {
                        Remove(c);
                        Note(c, "its stretch would have left a merged junction alongside another road (within " + ParallelArmDegrees.ToString("0", CultureInfo.InvariantCulture)
                            + " degrees: the game cannot build two roads lying on each other there), and other roads already make its connection, so it was left out");
                    }
                    LeftOutAlongside++;
                    any = true;
                }
            }

            // The stretch from node along arm to the next node that is not a plain join, when it may be left
            // out (see LeaveOutParallelArms); otherwise null. The piece about to be merged counts as a road.
            private List<Piece>? Redundant(Piece arm, string nodeId, Piece merging, Piece beside, string besideNode)
            {
                var chain = new List<Piece>();
                string at = nodeId;
                Piece current = arm;
                double length = 0;
                while (true)
                {
                    CarriagewayFacts? f = Facts(current);
                    if (current.Removed || current.Interchange || f == null || f.Class != RoadClass.Service || f.Grade || chain.Contains(current)) return null;
                    chain.Add(current);
                    length += current.Length;
                    string next = current.StartId == at ? current.EndId : current.StartId;
                    Node node = _nodes[next];
                    if (node.OnBoundary || next == nodeId || next == merging.StartId || next == merging.EndId || length > RoadCurveFit.MaximumLengthMetres * 2) return null;
                    if (node.Degree == 1)
                    {
                        // A dead end repeats no connection: it may only go where it lies on the road beside it all along.
                        RoadPoint[] course = Course(beside, besideNode);
                        double bound = (chain.Max(c => c.Type.WidthMeters) + beside.Type.WidthMeters) / 2d + LyingMarginMeters;
                        return chain.All(c => Samples(c.A, c.B, c.C, c.D, 8).All(s => DistanceToPolyline(s, course) <= bound)) ? chain : null;
                    }
                    if (node.Degree != 2) { at = next; break; }
                    current = node.Pieces[0] == current ? node.Pieces[1] : node.Pieces[0];
                    at = next;
                }
                // Each way the stretch can be driven must stay possible without it.
                bool forward = true, backward = true;
                string from = nodeId;
                foreach (Piece c in chain)
                {
                    bool along = c.StartId == from;
                    if (c.Type.OneWay) { if (along) backward = false; else forward = false; }
                    from = along ? c.EndId : c.StartId;
                }
                if (!forward && !backward) return null;
                double limit = 2d * length + AlongsideDetourMeters;
                var without = new HashSet<Piece>(chain);
                if (forward && ShortestPath(nodeId, at, without, limit) > limit) return null;
                if (backward && ShortestPath(at, nodeId, without, limit) > limit) return null;
                return chain;
            }

            // The course of a road from a node along arm, on through plain joins (at most twice the longest game edge).
            private RoadPoint[] Course(Piece arm, string nodeId)
            {
                var points = new List<RoadPoint>();
                var seen = new HashSet<Piece>();
                string at = nodeId;
                Piece current = arm;
                double length = 0;
                while (seen.Add(current) && length <= RoadCurveFit.MaximumLengthMetres * 2)
                {
                    RoadPoint[] s = Samples(current.A, current.B, current.C, current.D, 16);
                    points.AddRange(current.StartId == at ? s : s.Reverse());
                    length += current.Length;
                    string next = current.StartId == at ? current.EndId : current.StartId;
                    Node node = _nodes[next];
                    if (node.Degree != 2 || node.OnBoundary) break;
                    current = node.Pieces[0] == current ? node.Pieces[1] : node.Pieces[0];
                    at = next;
                }
                return points.ToArray();
            }

            // The shortest drivable distance between two nodes, not using the excluded pieces (beyond limit: infinity).
            private double ShortestPath(string from, string to, HashSet<Piece> excluded, double limit)
            {
                var best = new Dictionary<string, double>(StringComparer.Ordinal) { [from] = 0 };
                var open = new SortedSet<(double Distance, string Node)>(Comparer<(double, string)>.Create((x, y) =>
                    x.Item1 != y.Item1 ? x.Item1.CompareTo(y.Item1) : string.CompareOrdinal(x.Item2, y.Item2))) { (0, from) };
                while (open.Count > 0)
                {
                    (double d, string n) = open.Min;
                    open.Remove(open.Min);
                    if (n == to) return d;
                    if (!_nodes.TryGetValue(n, out Node? node)) continue;
                    foreach (Piece p in node.Pieces)
                    {
                        if (excluded.Contains(p) || p.StartId == p.EndId) continue;
                        if (p.Type.OneWay && p.StartId != n) continue;
                        string m = p.StartId == n ? p.EndId : p.StartId;
                        double dm = d + p.Length;
                        if (dm > limit || (best.TryGetValue(m, out double old) && old <= dm)) continue;
                        if (best.TryGetValue(m, out old)) open.Remove((old, m));
                        best[m] = dm;
                        open.Add((dm, m));
                    }
                }
                return double.PositiveInfinity;
            }

            /// <summary>
            /// Two junctions lie within each other's road surface: the piece between them is shorter
            /// than the half widths of the widest roads meeting at either end added together, so the
            /// game's two node areas overlap and it would build one tangled junction. They become one
            /// junction, while the merged junction stays small (at most
            /// <see cref="MaximumClusterArms"/> roads) and the two are not the two carriageways of a
            /// divided road (merging those would fold the carriageways into one point).
            /// </summary>
            private bool WithinFootprint(Piece piece, Node a, Node b)
            {
                double footprint = a.Pieces.Max(p => p.Type.WidthMeters) / 2d + b.Pieces.Max(p => p.Type.WidthMeters) / 2d;
                if (piece.Length >= footprint || a.Degree + b.Degree - 2 > MaximumClusterArms || CrossesDividedRoad(piece, a, b)) return false;
                if (_widthsWithoutLaneFill == null || _widthsWithoutLaneFill.Count == 0
                    || piece.Length < (a.Pieces.Max(WidthWithoutLaneFill) + b.Pieces.Max(WidthWithoutLaneFill)) / 2d)
                    return true;

                // A newly inferred width must not pull a connecting street sideways off its mapped course.
                var (keep, drop, at) = MergePosition(piece);
                return FitsMovedArms(piece, keep, at) && FitsMovedArms(piece, drop, at);

                double WidthWithoutLaneFill(Piece arm) => _widthsWithoutLaneFill.TryGetValue(arm.Road.SourceId, out double width)
                    ? Math.Min(width, arm.Type.WidthMeters) : arm.Type.WidthMeters;
            }

            private static bool FitsMovedArms(Piece connector, Node junction, RoadPoint at, bool includeSourceEnd = false)
            {
                foreach (Piece arm in junction.Pieces)
                {
                    if (arm == connector) continue;
                    var current = Oriented(arm, junction.Id);
                    if (!Fits(current)) return false;
                    if (!includeSourceEnd) continue;

                    RoadSubmission original = arm.Road;
                    var source = arm.StartId == junction.Id
                        ? new RoadCurveFit.Cubic(original.Start, original.Control1, original.Control2, original.End)
                        : new RoadCurveFit.Cubic(original.End, original.Control2, original.Control1, original.Start);
                    // An absorbed piece can give the arm a new endpoint. Check the original only where it still belongs to this junction.
                    if (junction.PreviousPositions.Contains(source.A) && !Fits(source)) return false;
                }
                return true;

                bool Fits(RoadCurveFit.Cubic curve)
                {
                    RoadPoint axis = Direction(curve.A, curve.B, curve.C, curve.D);
                    double sideways = Math.Abs((at.X - curve.A.X) * axis.Z - (at.Z - curve.A.Z) * axis.X);
                    return sideways <= StreetScores.MaximumEndMove + 1e-6;
                }
            }

            /// <summary>
            /// A piece shorter than its road type allows is joined to the neighbour it meets end to
            /// end (where no other road meets them), when both run the same way (one-way or two-way)
            /// and the joined curve keeps the source centreline within the narrower road's surface (half its width).
            /// The joined piece keeps the neighbour's road type.
            /// </summary>
            public (int Absorbed, int Merges) AbsorbShortPieces()
            {
                int absorbed = 0, merges = 0;
                foreach (Piece piece in ShortestFirst())
                {
                    if (piece.Removed || piece.StartId == piece.EndId || piece.Length >= Minimum(piece, piece.Type)) continue;
                    if (KeepShortTunnel(piece)) continue;
                    foreach (string end in new[] { piece.EndId, piece.StartId })
                    {
                        Node node = _nodes[end];
                        if (node.Degree != 2) continue;
                        Piece neighbour = node.Pieces[0] == piece ? node.Pieces[1] : node.Pieces[0];
                        if (neighbour == piece || neighbour.Type.OneWay != piece.Type.OneWay) continue;
                        if (!CanShareHighwayCourse(piece, neighbour) && !CanFitBridgeApproach(piece, neighbour, end)
                            && !CanAbsorbRampLanding(piece, neighbour, end)) continue;
                        if (IsHighway(piece) && (_restrictedJunctions?.Contains(end) == true
                            || _viaWays?.Contains(piece.Road.SourceId) == true || _viaWays?.Contains(neighbour.Road.SourceId) == true)) continue;
                        if ((SurfaceStreets.IsBlock(piece.Road) || SurfaceStreets.IsBlock(neighbour.Road))
                            && (piece.Road.PieceId != neighbour.Road.PieceId || piece.Type != neighbour.Type)) continue;
                        if (TryAbsorb(piece, neighbour, node))
                        {
                            absorbed++;
                            // The joined curve cuts corners, so it can end up a short piece between
                            // two junctions: merge those junctions now.
                            merges += MergeFrom(new[] { neighbour });
                            break;
                        }
                    }
                }
                return (absorbed, merges);
            }

            // Absorbing a short underpass into a surface road loses its level. Keep
            // both portals on the same route, with room for a ramp on each side.
            private bool KeepShortTunnel(Piece piece)
            {
                if (Facts(piece) is not { Grade: true, Level: -1, Highway: false }
                    || _viaWays?.Contains(piece.Road.SourceId) == true) return false;
                double required = Minimum(piece, piece.Type) + 0.5;
                if (required - piece.Length > StreetScores.MaximumEndMove) return false;
                var approaches = new List<(Node Joint, Piece Road, double Reserve)>();
                foreach (string id in new[] { piece.StartId, piece.EndId })
                {
                    Node joint = _nodes[id];
                    if (joint.OnBoundary || joint.Degree != 2 || _restrictedJunctions?.Contains(id) == true) return false;
                    Piece road = joint.Pieces[0] == piece ? joint.Pieces[1] : joint.Pieces[0];
                    if (Facts(road) is not { Grade: false, Level: 0, Highway: false }
                        || _viaWays?.Contains(road.Road.SourceId) == true || piece.Type.OneWay != road.Type.OneWay
                        || piece.Type.OneWay && (road.StartId == id) == (piece.StartId == id)) return false;
                    double grade = Math.Min(road.Type.MaxSlope ?? Bridges.GameSteepestGrade, Bridges.GameSteepestGrade);
                    if (grade <= 0) return false;
                    double reserve = Math.Max(Minimum(road, road.Type) + 0.5, Tunnels.DepthMetres / grade);
                    if (road.Length < reserve) return false;
                    approaches.Add((joint, road, reserve));
                }
                if (approaches[0].Road == approaches[1].Road) return false;
                foreach (var approach in approaches)
                {
                    if (!TryMoveJoint(piece, approach.Road, approach.Joint, required - piece.Length, required,
                        approach.Reserve, tolerance: 1, limitMove: true)) continue;
                    Note(piece, "kept the short tunnel by moving a portal along its approach");
                    Note(approach.Road, "its end moved along the approach to keep the mapped tunnel");
                    return true;
                }
                return false;
            }

            private bool TryAbsorb(Piece piece, Piece neighbour, Node joint)
            {
                string far = piece.StartId == joint.Id ? piece.EndId : piece.StartId;
                string neighbourFar = neighbour.StartId == joint.Id ? neighbour.EndId : neighbour.StartId;
                if (far == neighbourFar || neighbourFar == joint.Id) return false;

                // Orient both along one path: first ends at the joint, second starts there.
                bool pieceFirst = piece.EndId == joint.Id;
                bool sameWay = pieceFirst ? neighbour.StartId == joint.Id : neighbour.EndId == joint.Id;
                if (!sameWay && piece.Type.OneWay) return false; // one-way roads meeting head to head
                (RoadPoint A, RoadPoint B, RoadPoint C, RoadPoint D) p = (piece.A, piece.B, piece.C, piece.D);
                if (!sameWay) p = (p.D, p.C, p.B, p.A);
                var n = (neighbour.A, neighbour.B, neighbour.C, neighbour.D);
                bool neighbourFirst = neighbour.EndId == joint.Id;
                var first = neighbourFirst ? n : p;
                var second = neighbourFirst ? p : n;

                double firstLength = CurveLength(first.Item1, first.Item2, first.Item3, first.Item4);
                double secondLength = CurveLength(second.Item1, second.Item2, second.Item3, second.Item4);
                double total = firstLength + secondLength;
                if (total > RoadCurveFit.MaximumLengthMetres) return false; // longer than one game edge
                RoadPoint start = first.Item1, end = second.Item4;
                RoadPoint b = Along(start, Direction(start, first.Item2, first.Item3, first.Item4), Distance(start, first.Item2) + (total - firstLength) / 3d);
                RoadPoint c = Along(end, Direction(end, second.Item3, second.Item2, second.Item1), Distance(end, second.Item3) + (total - secondLength) / 3d);

                double tolerance = Math.Min(piece.Type.WidthMeters, neighbour.Type.WidthMeters) / 2d;
                RoadPoint[] merged = Samples(start, b, c, end, 32);
                foreach (RoadPoint s in Samples(first.Item1, first.Item2, first.Item3, first.Item4, 8).Concat(Samples(second.Item1, second.Item2, second.Item3, second.Item4, 8)))
                    if (DistanceToPolyline(s, merged) > tolerance) return false;

                Remove(piece);
                _nodes[joint.Id].Pieces.Clear();
                _nodes.Remove(joint.Id);
                if (neighbourFirst) neighbour.EndId = far; else neighbour.StartId = far;
                _nodes[far].Pieces.Add(neighbour);
                neighbour.A = start; neighbour.B = b; neighbour.C = c; neighbour.D = end;
                neighbour.Measure();
                if (neighbour.Road.Feature != piece.Road.Feature)
                {
                    Note(piece, "its " + Metres(piece.Length) + " piece was absorbed into the neighbouring " + neighbour.Road.Feature);
                    _builtByNeighbour.Add(piece.Road.Feature);
                    RecordTunnelCarrier(piece, neighbour);
                    Note(neighbour, "a neighbouring road's short piece was absorbed into it");
                }
                else if (neighbour.Road.PieceId != piece.Road.PieceId)
                    Note(piece, "a " + Metres(piece.Length) + " piece was joined to the next piece of the same road");
                return true;
            }

            /// <summary>
            /// Two pieces joining the same two junctions whose road surfaces lie on each other all
            /// along (every sample of each within the two half widths of the other) are a closed loop
            /// the game cannot build: their outlines fold at both junctions, which it refuses as an
            /// invalid shape (ticket #78: 26% of such ground pieces in San Francisco were flagged on
            /// the piece itself, against 3% of all ground pieces). They become one piece: opposite
            /// one-way roads one two-way road (the catalogue's two-way type for the more important
            /// class and the larger lane count), otherwise the more important road, a two-way road
            /// before a one-way one. Pairs where only one is a bridge or tunnel, or with no two-way
            /// type, are left as they are.
            /// </summary>
            public int JoinStackedPieces()
            {
                int joined = 0;
                var groups = _pieces.Where(p => !p.Removed && p.StartId != p.EndId)
                    .GroupBy(p => string.CompareOrdinal(p.StartId, p.EndId) < 0 ? p.StartId + "\n" + p.EndId : p.EndId + "\n" + p.StartId, StringComparer.Ordinal)
                    .Where(g => g.Count() > 1).ToArray();
                foreach (IGrouping<string, Piece> group in groups)
                {
                    Piece[] list = group.OrderBy(p => p.Order).ToArray();
                    for (int i = 0; i < list.Length; i++)
                        for (int j = i + 1; j < list.Length; j++)
                        {
                            Piece a = list[i], b = list[j];
                            if (a.Removed || b.Removed || !OnEachOther(a, b)) continue;
                            if (TryJoinStacked(a, b)) joined++;
                        }
                }
                return joined;
            }

            private static bool OnEachOther(Piece a, Piece b)
            {
                double bound = (a.Type.WidthMeters + b.Type.WidthMeters) / 2d;
                RoadPoint[] la = Samples(a.A, a.B, a.C, a.D, 16), lb = Samples(b.A, b.B, b.C, b.D, 16);
                return la.All(s => DistanceToPolyline(s, lb) <= bound) && lb.All(s => DistanceToPolyline(s, la) <= bound);
            }

            // a comes first in plan order (the more important road).
            private bool TryJoinStacked(Piece a, Piece b)
            {
                if (SurfaceStreets.IsBlock(a.Road) || SurfaceStreets.IsBlock(b.Road)) return false;
                CarriagewayFacts? fa = Facts(a), fb = Facts(b);
                if (fa?.Highway == true || fb?.Highway == true)
                {
                    // A ramp and a surface way on the same curve can represent the very
                    // same connection. Leave distinct carriageways and restricted turns alone.
                    if (fa?.Highway == fb?.Highway || !(fa?.Highway == true ? fa.Link : fb!.Link)
                        || a.Type.OneWay != b.Type.OneWay || a.Type.OneWay && a.StartId != b.StartId
                        || _restrictedJunctions?.Contains(a.StartId) == true || _restrictedJunctions?.Contains(a.EndId) == true
                        || _viaWays?.Contains(a.Road.SourceId) == true || _viaWays?.Contains(b.Road.SourceId) == true) return false;
                }
                if ((fa?.Grade ?? false) != (fb?.Grade ?? false)) return false;
                if (a.Type.OneWay && b.Type.OneWay && a.StartId == b.EndId)
                {
                    // Opposite one-way roads: one two-way road on the more important one's curve.
                    if (fa == null || fb == null) return false;
                    // A motorway ramp on a street becomes that street, two-way: motorways are never two-way roads here.
                    RoadClass[] classes = new[] { fa.Class, fb.Class }.Where(c => c != RoadClass.Motorway && c != RoadClass.MotorwayLink).ToArray();
                    if (classes.Length == 0) return false;
                    RoadClass roadClass = classes.Min();
                    int lanes = Math.Max(a.Type.ForwardLanes ?? 1, b.Type.ForwardLanes ?? 1);
                    RoadTypeChoice? found = _catalogue.Find(roadClass, RoadDirection.TwoWay, lanes);
                    if (found == null) return false;
                    // The widest two-way type the piece is long enough for once the other is gone (b
                    // meets both of its junctions, so each counts one road fewer).
                    bool connected = _nodes[a.StartId].Degree > 2 || _nodes[a.EndId].Degree > 2;
                    RoadType[] candidates = new[] { found.Best }.Concat(found.NarrowerAlternatives).Where(t => !t.OneWay).ToArray();
                    // and whose half width its tightest bend still allows (the bends are checked already).
                    double radius = RoadCurveFit.MinimumRadius(a.A, a.B, a.C, a.D);
                    RoadType? type = candidates.FirstOrDefault(t => a.Length >= Base(t) * (connected ? 2d : 1d) && radius >= t.WidthMeters / 2d);
                    if (type == null) return false;
                    var choice = new RoadTypeChoice(type, candidates.Where(t => t.WidthMeters < type.WidthMeters));
                    a.Type = type;
                    a.Choice = choice;
                    Remove(b);
                    Note(a, "joined with " + b.Road.Feature + ", the opposite one-way road on top of it between the same two junctions, into one two-way " + Name(type));
                    Note(b, "joined with " + a.Road.Feature + ", the opposite one-way road on top of it between the same two junctions, into one two-way " + Name(type));
                    _builtByNeighbour.Add(b.Road.Feature);
                    RecordTunnelCarrier(b, a);
                    return true;
                }
                // Otherwise one piece carries both: a two-way road before a one-way one, else the more important.
                Piece keep = a.Type.OneWay && !b.Type.OneWay ? b : a, drop = keep == a ? b : a;
                Remove(drop);
                Note(drop, "its piece ran on top of " + keep.Road.Feature + " between the same two junctions and was joined into it (two roads there fold both junctions)");
                Note(keep, "a road running on top of it between the same two junctions, " + drop.Road.Feature + ", was joined into it");
                _builtByNeighbour.Add(drop.Road.Feature);
                RecordTunnelCarrier(drop, keep);
                return true;
            }

            private void RecordTunnelCarrier(Piece tunnel, Piece carrier)
            {
                if (tunnel.Road.Feature != carrier.Road.Feature && Facts(tunnel)?.Level < 0)
                    TunnelCarriers.Add((tunnel.Road.Feature, carrier.Road.Feature));
            }

            private CarriagewayFacts? Facts(Piece piece) =>
                _carriageways != null && _carriageways.TryGetValue(piece.Road.SourceId, out CarriagewayFacts? f) ? f : null;

            /// <summary>
            /// The pre-check of every piece still shorter than its road type allows: a dead end is
            /// set aside for the finished plan; otherwise the widest narrower type that fits is chosen; a piece no type fits
            /// is kept connected (ticket-120): lengthened along the road it continues, else its two ends
            /// merged into one junction (<see cref="CanMergeEnds"/>). Only a piece with neither option is
            /// left out: CS2 cannot build a road that short, so it is never forced.
            /// </summary>
            public (int Skipped, int Narrower, int TooShort) PreCheck(List<ShortDeadEnds.Candidate>? deadEnds)
            {
                int skipped = 0, narrower = 0, tooShort = 0, lengthened = 0, connected = 0;
                var tips = new HashSet<string>(_nodes.Values.Where(n => n.Degree == 1).Select(n => n.Id), StringComparer.Ordinal);
                // Shortest first; a merge moves the roads at the merged node, so those are looked at again.
                var pending = new Stack<Piece>(ShortestFirst().Reverse());
                while (pending.Count > 0)
                {
                    Piece piece = pending.Pop();
                    if (piece.Removed) continue;
                    double minimum = Minimum(piece, piece.Type);
                    if (piece.Length >= minimum) continue;
                    if (_nodes[piece.StartId].Degree == 1 || _nodes[piece.EndId].Degree == 1)
                    {
                        bool atStart = _nodes[piece.EndId].Degree > 1;
                        string tip = atStart ? piece.StartId : piece.EndId;
                        string junction = atStart ? piece.EndId : piece.StartId;
                        string reason = "a " + Metres(piece.Length) + " dead end piece is shorter than the game's minimum of " + Metres(minimum) + " for " + Name(piece.Type);
                        deadEnds?.Add(new ShortDeadEnds.Candidate(Submission(piece), piece.Type, piece.Choice.NarrowerAlternatives,
                            atStart, tips.Contains(tip) && !_nodes[tip].OnBoundary, tips.Contains(junction), Facts(piece)?.Grade == true, reason));
                        Remove(piece);
                        Note(piece, reason);
                        skipped++;
                        continue;
                    }
                    Node a = _nodes[piece.StartId], b = _nodes[piece.EndId];
                    if (CrowdedSurfaceConnector(piece, a, b) && FitShortConnector(piece, a, b))
                    {
                        Note(piece, "its directional junctions were kept apart by lengthening the short connector within 10 m");
                        lengthened++;
                        foreach (Piece arm in a.Pieces.Concat(b.Pieces).Distinct()) pending.Push(arm);
                        continue;
                    }
                    RoadType? fits = piece.Choice.NarrowerAlternatives.FirstOrDefault(t => piece.Length >= Minimum(piece, t));
                    if (fits != null)
                    {
                        Note(piece, "a " + Metres(piece.Length) + " piece uses the narrower " + Name(fits) + " because " + Name(piece.Type) + " needs at least " + Metres(minimum));
                        piece.Type = fits;
                        narrower++;
                        continue;
                    }
                    double before = piece.Length;
                    if (Lengthen(piece))
                    {
                        Note(piece, "a " + Metres(before) + " piece too short for the game was lengthened to " + Metres(piece.Length) + " by moving its join with the road it continues "
                            + "back along that road (left out, it would have left that road ending in a dead end)");
                        lengthened++;
                        // The refitted piece cuts the corner at the old join: ease it where that bends too tight.
                        EaseBends(new[] { piece });
                        pending.Push(piece);
                        continue;
                    }
                    if (CanMergeEnds(piece) && LeaveOutParallelArms(piece))
                    {
                        // Ticket-126: a row alongside another was left out; the piece is looked at again.
                        pending.Push(piece);
                        continue;
                    }
                    if (CanMergeEnds(piece))
                    {
                        double largest = LargestEndMove;
                        LargestEndMove = 0;
                        Node keep = MergeNodes(piece, "a " + Metres(piece.Length) + " piece between two junctions, too short for CS2 to build with any road type ("
                            + Metres(minimum) + " for " + Name(piece.Type) + "), was merged into one junction with the roads at its ends, so they stay connected");
                        if (IsHighway(piece)) _builtByNeighbour.Add(piece.Road.Feature);
                        LargestConnectedMove = Math.Max(LargestConnectedMove, LargestEndMove);
                        LargestEndMove = Math.Max(largest, LargestEndMove);
                        connected++;
                        // A moved end turns its road's first metres: ease any bend that became too tight.
                        EaseBends(keep.Pieces.ToArray());
                        foreach (Piece other in keep.Pieces) pending.Push(other);
                        continue;
                    }
                    if (LengthenHighwayApproach(piece, out Node? moved))
                    {
                        Note(piece, "a " + Metres(before) + " piece too short for the game was lengthened to " + Metres(piece.Length)
                            + " by moving its approach junction within 10 m, keeping its original connections");
                        lengthened++;
                        foreach (Piece other in moved!.Pieces) pending.Push(other);
                        continue;
                    }
                    if (IsShortAsymmetricStreet(piece) && FitShortConnector(piece, a, b, keepLaneCapacity: true))
                    {
                        Note(piece, "a " + Metres(before) + " piece too short for its road type was lengthened to " + Metres(piece.Length)
                            + " while keeping its mapped lanes and both junctions");
                        lengthened++;
                        foreach (Piece arm in a.Pieces.Concat(b.Pieces).Distinct()) pending.Push(arm);
                        continue;
                    }
                    Remove(piece);
                    Note(piece, "a " + Metres(piece.Length) + " piece between two junctions is shorter than CS2 can build (" + Metres(minimum) + " for " + Name(piece.Type)
                        + ", and no narrower road type fits), so it was left out rather than forced");
                    tooShort++;
                }
                Lengthened = lengthened;
                Connected = connected;
                return (skipped, narrower, tooShort);
            }

            private bool IsShortAsymmetricStreet(Piece piece) =>
                piece.Type.HasAsymmetricLanes && !piece.Type.IsRoadBuilder && piece.StartId != piece.EndId && !SurfaceStreets.IsBlock(piece.Road)
                && Facts(piece) is { } facts && facts.Class > RoadClass.Trunk && SurfaceStreets.IsSurface(facts)
                && piece.Length >= 2 * (MinimumEdgeLengthFloorMeters + LengthBufferMeters)
                && piece.Length < Minimum(piece, piece.Type);

            /// <summary>
            /// Ticket-120: a piece too short to build whose two ends can become one junction without
            /// moving a bridge or tunnel end (both ends at grade). Merged, every road meeting either end
            /// stays connected (the drivability check found the left-out pieces to be the largest source
            /// of dead ends and split junctions). Not where both ends lie on the map edge.
            /// </summary>
            private bool CanMergeEnds(Piece piece)
            {
                if (piece.StartId == piece.EndId) return false;
                Node a = _nodes[piece.StartId], b = _nodes[piece.EndId];
                if (a.OnBoundary && b.OnBoundary || !CanMergeArms(piece, a, b)) return false;
                // Another road between the same two nodes would become a closed loop (an invalid shape); it keeps
                // them connected anyway, so the short piece can go.
                if (a.Pieces.Any(p => p != piece && (p.StartId == b.Id || p.EndId == b.Id))) return false;
                if (IsHighway(piece) && !CanShareApproachJunction(piece, a, b))
                    return CanCollapseHighway(piece, a, b);
                return !a.Pieces.Concat(b.Pieces).Any(p => Facts(p)?.Grade ?? false) && CanMoveTogether(piece);
            }

            /// <summary>Pieces too short for the game lengthened along the road they continue (<see cref="Lengthen"/>).</summary>
            public int Lengthened { get; private set; }

            /// <summary>Pieces too short for the game whose two ends were merged into one junction instead of leaving them out (<see cref="CanMergeEnds"/>).</summary>
            public int Connected { get; private set; }

            /// <summary>The farthest a road end was moved by <see cref="Connected"/> merges (metres).</summary>
            public double LargestConnectedMove { get; private set; }

            /// <summary>
            /// Ticket #110 (SF's ramp 765856754 onto I 80 at the Hospital Curve): a piece too short for
            /// any road type that ends at a plain join with one other road (two pieces meeting end to
            /// end) would, left out, leave that road ending in a dead end: the ramp then stopped 10 m short
            /// of the motorway it joins, and the bridge plan brought its end down into the air. Instead
            /// the join moves along that road far enough for the piece to reach its type's minimum, as long
            /// as that road stays long enough itself and the lengthened piece keeps both roads' mapped
            /// course within half its width. No junction moves and no road is added or removed. Where one
            /// of the two is a motorway or ramp type, or (ticket-120) neither is a bridge or tunnel piece.
            /// </summary>
            private bool Lengthen(Piece piece)
            {
                foreach (string joint in new[] { piece.StartId, piece.EndId })
                {
                    Node node = _nodes[joint];
                    if (node.Degree != 2 || node.OnBoundary || piece.StartId == piece.EndId) continue;
                    Piece neighbour = node.Pieces[0] == piece ? node.Pieces[1] : node.Pieces[0];
                    if (neighbour == piece || neighbour.StartId == neighbour.EndId) continue;
                    bool highway = IsHighway(piece) || IsHighway(neighbour);
                    bool continuousHighway = highway && (IsHighway(piece) && IsHighway(neighbour)
                        || Facts(piece)?.Class == Facts(neighbour)?.Class
                        && piece.Road.Name.Length > 0 && piece.Road.Name == neighbour.Road.Name);
                    // A short two-way ramp can borrow length from a one-way mainline
                    // at a plain node. Moving that node changes no available turn.
                    bool twoWayRampLanding = IsHighway(piece) && IsHighway(neighbour) && IsRamp(piece) && !IsRamp(neighbour)
                        && !piece.Type.OneWay && neighbour.Type.OneWay;
                    if (highway && (!continuousHighway || !twoWayRampLanding
                        && (IsRamp(piece) != IsRamp(neighbour) || piece.Type.OneWay != neighbour.Type.OneWay)
                        || piece.Type.OneWay && neighbour.Type.OneWay && (piece.StartId == joint) == (neighbour.StartId == joint)
                        || Facts(piece)!.Level * Facts(neighbour)!.Level < 0 || _restrictedJunctions?.Contains(joint) == true
                        || _viaWays?.Contains(piece.Road.SourceId) == true || _viaWays?.Contains(neighbour.Road.SourceId) == true)) continue;
                    if (!continuousHighway && (SurfaceStreets.IsBlock(piece.Road) || SurfaceStreets.IsBlock(neighbour.Road))
                        && piece.Road.PieceId != neighbour.Road.PieceId) continue;
                    // Ticket #110 allowed motorways and their ramps only (on streets a longer piece shifted tunnel and
                    // bridge ramps of ground roads). Ticket-120: streets too, unless one of the two is a bridge or tunnel
                    // piece; the other connected option, merging both ends into one junction, moves ends further.
                    if (!piece.Type.Highway && !neighbour.Type.Highway && ((Facts(piece)?.Grade ?? false) || (Facts(neighbour)?.Grade ?? false))) continue;
                    string far = piece.StartId == joint ? piece.EndId : piece.StartId;
                    string neighbourFar = neighbour.StartId == joint ? neighbour.EndId : neighbour.StartId;
                    if (far == neighbourFar) continue;
                    // Long enough for its own type even if a later pass raises it onto a bridge (the
                    // game's raised minimum floors the edge at 8 m) or widens it back from a narrower one.
                    RoadType type = piece.Type;
                    // Into a junction, the arms beside it overlap the piece's first metres: half as long again
                    // where the road it continues allows, so a raised piece there is not all overlap (the game's invalid shape).
                    double before = piece.Length;
                    var targets = _nodes[far].Degree >= 3 ? new[] { 3d * Base(type) + 0.5, 2d * Base(type) + 0.5 } : new[] { 2d * Base(type) + 0.5 };
                    foreach (double required in targets)
                    {
                        if (required <= before) continue;
                        if (TryMoveJoint(piece, neighbour, node, required - before, required, Minimum(neighbour, neighbour.Type) + 0.5,
                            Math.Min(type.WidthMeters, neighbour.Type.WidthMeters) / 2d, highway))
                        {
                            if (neighbour.Road.Feature != piece.Road.Feature)
                                Note(neighbour, "its end joining " + piece.Road.Feature + " moved back along it, so that road's short piece could be built");
                            return true;
                        }
                    }
                }
                return false;
            }

            // Moves the join of piece and neighbour <paramref name="need"/> metres along the neighbour:
            // the neighbour keeps its curve up to there exactly (split there), the piece takes the rest.
            // The refitted piece cuts the corner at the old join, so the move grows until it is long enough.
            private bool TryMoveJoint(Piece piece, Piece neighbour, Node joint, double need, double required, double neighbourMinimum, double tolerance, bool limitMove)
            {
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    if (neighbour.Length - need < neighbourMinimum || limitMove && need > StreetScores.MaximumEndMove) return false;
                    double got = TryMoveJointOnce(piece, neighbour, joint, need, tolerance, commit: false);
                    if (got < 0) return false;
                    if (got >= required) return TryMoveJointOnce(piece, neighbour, joint, need, tolerance, commit: true) >= 0;
                    need += required - got + 0.1;
                }
                return false;
            }

            // The refitted piece's length, or -1 where the fit leaves the mapped course; moves the join only with commit.
            private double TryMoveJointOnce(Piece piece, Piece neighbour, Node joint, double need, double tolerance, bool commit,
                Func<RoadPoint, bool>? adjustRamp = null, bool splitLong = false)
            {
                // The neighbour oriented to end at the join.
                bool neighbourEnds = neighbour.EndId == joint.Id;
                (RoadPoint A, RoadPoint B, RoadPoint C, RoadPoint D) n = neighbourEnds
                    ? (neighbour.A, neighbour.B, neighbour.C, neighbour.D) : (neighbour.D, neighbour.C, neighbour.B, neighbour.A);
                // The parameter where the neighbour has (length - need) behind it.
                double keep = neighbour.Length - need, t = 1, walked = 0;
                RoadPoint previous = n.A;
                const int steps = 64;
                for (int i = 1; i <= steps; i++)
                {
                    double ti = i / (double)steps;
                    RoadPoint p = Evaluate(n.A, n.B, n.C, n.D, ti);
                    double step = Distance(previous, p);
                    if (walked + step >= keep)
                    {
                        t = (i - 1) / (double)steps + (step <= 0 ? 0 : (keep - walked) / step) / steps;
                        break;
                    }
                    walked += step;
                    previous = p;
                }
                // De Casteljau split at t: [0,t] stays the neighbour's, [t,1] goes to the piece.
                RoadPoint L(RoadPoint a, RoadPoint b) => new RoadPoint(a.X + (b.X - a.X) * t, a.Z + (b.Z - a.Z) * t);
                RoadPoint ab = L(n.A, n.B), bc = L(n.B, n.C), cd = L(n.C, n.D), abc = L(ab, bc), bcd = L(bc, cd), split = L(abc, bcd);
                if (joint.Generalised && !WithinStreetMove(joint, split)) return -1;
                var kept = (n.A, ab, abc, split);
                var tail = (split, bcd, cd, n.D);
                // The piece oriented to start at the join.
                bool pieceStarts = piece.StartId == joint.Id;
                var p0 = pieceStarts ? (piece.A, piece.B, piece.C, piece.D) : (piece.D, piece.C, piece.B, piece.A);
                double tailLength = CurveLength(tail.Item1, tail.Item2, tail.Item3, tail.Item4), pieceLength = piece.Length, total = tailLength + pieceLength;
                if (total > RoadCurveFit.MaximumLengthMetres * (splitLong ? 2 : 1)) return -1;
                RoadPoint start = split, end = p0.Item4;
                RoadPoint b2 = Along(start, Direction(start, tail.Item2, tail.Item3, tail.Item4), total / 3d);
                RoadPoint c2 = Along(end, Direction(end, p0.Item3, p0.Item2, p0.Item1), total / 3d);
                RoadPoint[] merged = Samples(start, b2, c2, end, 32);
                foreach (RoadPoint s in Samples(tail.Item1, tail.Item2, tail.Item3, tail.Item4, 8).Concat(Samples(p0.Item1, p0.Item2, p0.Item3, p0.Item4, 8)))
                    if (DistanceToPolyline(s, merged) > tolerance) return -1;
                if (adjustRamp != null && !adjustRamp(split)) return -1;
                if (!commit) return CurveLength(start, b2, c2, end);

                if (neighbourEnds) { neighbour.A = kept.Item1; neighbour.B = kept.Item2; neighbour.C = kept.Item3; neighbour.D = kept.Item4; }
                else { neighbour.A = kept.Item4; neighbour.B = kept.Item3; neighbour.C = kept.Item2; neighbour.D = kept.Item1; }
                if (pieceStarts) { piece.A = start; piece.B = b2; piece.C = c2; piece.D = end; }
                else { piece.A = end; piece.B = c2; piece.C = b2; piece.D = start; }
                if (HasSurfaceBlocks) joint.PreviousPositions.Add(joint.Position);
                joint.Position = split;
                neighbour.Measure();
                piece.Measure();
                return piece.Length;
            }

            /// <summary>
            /// The pre-check of bends: a piece bending tighter than half its road's width folds
            /// the road's outline, which the game refuses as an invalid shape
            /// (Game.Net.ValidationHelpers.CheckSegmentShape, 1.6.4f1). Such a bend is eased by
            /// shortening the curve's handles while it stays within half the road's width of
            /// where it was; else the widest narrower type whose half width fits the bend is
            /// chosen; else the piece is left out with the reason.
            /// </summary>
            /// <summary>The widest gap between the two ends of a hairpin that are made one point: each end moves half of it, within the 10 m limit.</summary>
            public const double HairpinGapMetres = 20d;

            /// <summary>How far a bend too tight to build may be eased off its mapped line (the sideways move limit).</summary>
            public const double WideEaseMetres = 10d;

            /// <summary>Bends eased further than half the road's width instead of being left out.</summary>
            public int WideEased { get; private set; }

            /// <summary>Hairpins too tight to build drawn as a sharp turn at one point instead of being left out.</summary>
            public int Hairpins { get; private set; }

            public (int Eased, int Narrower, int Skipped) PreCheckBends() => PreCheckBends(_pieces.ToArray(), easeOnly: false);

            // Ticket-120: after a short piece was kept connected, its moved or refitted neighbours are only eased
            // (never narrowed or left out: leaving one out would cut the connection just kept).
            private void EaseBends(IReadOnlyList<Piece> pieces) => PreCheckBends(pieces, easeOnly: true);

            private (int Eased, int Narrower, int Skipped) PreCheckBends(IReadOnlyList<Piece> pieces, bool easeOnly)
            {
                int eased = 0, narrower = 0, skipped = 0;
                foreach (Piece piece in pieces)
                {
                    if (piece.Removed) continue;
                    double radius = RoadCurveFit.MinimumRadius(piece.A, piece.B, piece.C, piece.D);
                    if (radius >= piece.Type.WidthMeters / 2d) continue;
                    RoadPoint[] before = Samples(piece.A, piece.B, piece.C, piece.D, 32);
                    bool done = false;
                    foreach (double k in new[] { 0.75, 0.5, 0.25, 0d })
                    {
                        RoadPoint b = new RoadPoint(piece.A.X + (piece.B.X - piece.A.X) * k, piece.A.Z + (piece.B.Z - piece.A.Z) * k);
                        RoadPoint c = new RoadPoint(piece.D.X + (piece.C.X - piece.D.X) * k, piece.D.Z + (piece.C.Z - piece.D.Z) * k);
                        if (k == 0d) { b = new RoadPoint(piece.A.X + (piece.D.X - piece.A.X) / 3, piece.A.Z + (piece.D.Z - piece.A.Z) / 3); c = new RoadPoint(piece.A.X + 2 * (piece.D.X - piece.A.X) / 3, piece.A.Z + 2 * (piece.D.Z - piece.A.Z) / 3); }
                        if (RoadCurveFit.MinimumRadius(piece.A, b, c, piece.D) < piece.Type.WidthMeters / 2d) continue;
                        RoadPoint[] after = Samples(piece.A, b, c, piece.D, 32);
                        if (before.Any(s => DistanceToPolyline(s, after) > piece.Type.WidthMeters / 2d)) continue;
                        piece.B = b; piece.C = c; piece.Measure();
                        Note(piece, "a piece bending tighter than the road is wide was eased into a gentler curve");
                        eased++; done = true;
                        break;
                    }
                    if (done || easeOnly) continue;
                    RoadType? fits = piece.Choice.NarrowerAlternatives.FirstOrDefault(t => radius >= t.WidthMeters / 2d && piece.Length >= Minimum(piece, t));
                    if (fits != null)
                    {
                        Note(piece, "a piece bending with a radius of " + Metres(radius) + " uses the narrower " + Name(fits) + " because " + Name(piece.Type) + " is too wide for the bend");
                        piece.Type = fits;
                        narrower++;
                        continue;
                    }
                    if (SurfaceStreets.IsBlock(piece.Road)) continue;
                    if (piece.Type.OneWay && piece.Type.ForwardLanes > 0 && piece.StartId != piece.EndId
                        && _nodes[piece.StartId].Pieces.Any(p => p != piece && p.Road.SourceId == piece.Road.SourceId && p.EndId == piece.StartId)
                        && _nodes[piece.EndId].Pieces.Any(p => p != piece && p.Road.SourceId == piece.Road.SourceId && p.StartId == piece.EndId))
                    {
                        Note(piece, "kept a tight turn for placement because leaving it out would break the mapped one-way road");
                        continue;
                    }
                    // Eased further than half its width, within the 10 m a road may be moved sideways (2026-12-04): a road a
                    // few metres off its mapped bend instead of a gap in the road.
                    foreach (double k in new[] { 0.75, 0.5, 0.25, 0d })
                    {
                        RoadPoint b = new RoadPoint(piece.A.X + (piece.B.X - piece.A.X) * k, piece.A.Z + (piece.B.Z - piece.A.Z) * k);
                        RoadPoint c = new RoadPoint(piece.D.X + (piece.C.X - piece.D.X) * k, piece.D.Z + (piece.C.Z - piece.D.Z) * k);
                        if (k == 0d) { b = new RoadPoint(piece.A.X + (piece.D.X - piece.A.X) / 3, piece.A.Z + (piece.D.Z - piece.A.Z) / 3); c = new RoadPoint(piece.A.X + 2 * (piece.D.X - piece.A.X) / 3, piece.A.Z + 2 * (piece.D.Z - piece.A.Z) / 3); }
                        if (RoadCurveFit.MinimumRadius(piece.A, b, c, piece.D) < piece.Type.WidthMeters / 2d) continue;
                        RoadPoint[] after = Samples(piece.A, b, c, piece.D, 32);
                        double off = before.Max(s => DistanceToPolyline(s, after));
                        if (off > WideEaseMetres || CurveLength(piece.A, b, c, piece.D) < Minimum(piece, piece.Type)) continue;
                        piece.B = b; piece.C = c; piece.Measure();
                        Note(piece, "a piece bending with a radius of " + Metres(radius) + ", tighter than the game builds, was eased into a gentler curve up to " + Metres(off) + " from its mapped line");
                        eased++; WideEased++; done = true;
                        break;
                    }
                    if (done) continue;
                    // A hairpin (Navagio's cliff road, 2026-12-04): its two ends lie closer together than the road can turn
                    // between, so they become one junction where the road turns back on itself, rather than a gap in the road.
                    if (piece.StartId != piece.EndId && _nodes[piece.StartId].Degree == 2 && _nodes[piece.EndId].Degree == 2
                        && Distance(piece.A, piece.D) <= HairpinGapMetres && CanMergeEnds(piece))
                    {
                        double length = piece.Length;
                        Node keep = MergeNodes(piece, "a " + Metres(length) + " hairpin bending with a radius of " + Metres(radius)
                            + ", tighter than half the width of any road type that fits it, was drawn as a sharp turn at one point (its two ends, "
                            + Metres(Distance(piece.A, piece.D)) + " apart, became one), so the road stays in one piece");
                        Hairpins++;
                        EaseBends(keep.Pieces.ToArray());
                        continue;
                    }
                    Remove(piece);
                    Note(piece, "a " + Metres(piece.Length) + " piece bends with a radius of " + Metres(radius) + ", tighter than half the width of any road type that fits it; the game refuses such a shape as invalid, so it was left out");
                    skipped++;
                }
                return (eased, narrower, skipped);
            }

            /// <summary>
            /// The pre-check of divided roads left as two one-way carriageways: where a carriageway's
            /// centreline runs closer to its opposite carriageway (same name, the other way) than
            /// <see cref="CarriagewayOverlap"/> of its road type's width, the two roads overlap beyond
            /// their sidewalks and the game refuses them at their junctions as invalid shapes. The widest
            /// narrower one-way type that keeps within that share of the gap is chosen; a gap too narrow
            /// for any type is left as it is.
            /// </summary>
            public int PreCheckCarriageways()
            {
                int narrower = 0;
                var candidates = _pieces.Where(p => !p.Removed && p.Type.OneWay && !p.Type.Highway && p.Road.Name.Length != 0).ToArray();
                foreach (IGrouping<string, Piece> road in candidates.GroupBy(p => p.Road.Name, StringComparer.Ordinal))
                {
                    Piece[] same = road.ToArray();
                    if (same.Length < 2) continue;
                    var lines = same.ToDictionary(p => p, p => Samples(p.A, p.B, p.C, p.D, 8));
                    foreach (Piece piece in same)
                    {
                        if (SurfaceStreets.IsBlock(piece.Road)) continue;
                        RoadPoint[] own = lines[piece];
                        double gap = double.MaxValue;
                        foreach (Piece other in same)
                        {
                            if (other == piece || other.Road.SourceId == piece.Road.SourceId) continue;
                            RoadPoint[] line = lines[other];
                            // Opposite carriageways run the other way.
                            if ((piece.D.X - piece.A.X) * (other.D.X - other.A.X) + (piece.D.Z - piece.A.Z) * (other.D.Z - other.A.Z) >= 0) continue;
                            // Away from the piece ends, where carriageways meet at junctions.
                            for (int i = 2; i <= 6; i++) gap = Math.Min(gap, DistanceToPolyline(own[i], line));
                        }
                        if (gap >= CarriagewayOverlap * piece.Type.WidthMeters) continue;
                        RoadType? fits = piece.Choice.NarrowerAlternatives.FirstOrDefault(t => t.OneWay && CarriagewayOverlap * t.WidthMeters <= gap && piece.Length >= Minimum(piece, t));
                        if (fits == null) continue;
                        Note(piece, "a piece uses the narrower " + Name(fits) + " because its opposite carriageway runs " + Metres(gap) + " away, closer than " + Name(piece.Type) + " is wide");
                        piece.Type = fits;
                        narrower++;
                    }
                }
                return narrower;
            }

            public void UpdateReport(List<ReportEntry> report)
            {
                if (_notes.Count == 0) return;
                var remaining = _pieces.Where(p => !p.Removed).GroupBy(p => p.Road.Feature, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                for (int i = 0; i < report.Count; i++)
                {
                    ReportEntry entry = report[i];
                    if (!_notes.TryGetValue(entry.Feature, out List<string>? notes) || entry.Outcome == Outcome.Skipped) continue;
                    string reason = string.Join("; ", notes);
                    if (!remaining.ContainsKey(entry.Feature) && !_builtByNeighbour.Contains(entry.Feature))
                        report[i] = new ReportEntry(Outcome.Skipped, entry.Feature, reason, entry.Count);
                    else
                        report[i] = new ReportEntry(Outcome.Approximated, entry.Feature, entry.Reason.Length == 0 ? reason : entry.Reason + "; " + reason, entry.Count);
                }
            }

            public List<RoadSubmission> Submissions() => _pieces.Where(p => !p.Removed).OrderBy(p => p.Order).Select(Submission).ToList();

            /// <summary>Contacts at least this deep are acted on: the game refuses most of those when it re-checks a built road (issue #81).</summary>
            internal const double DeepContactMetres = 3d;

            /// <summary>
            /// Issue #81: two roads at neighbouring junctions whose surfaces reach into each other by
            /// <see cref="DeepContactMetres"/> or more, joined by one piece. Where the junction merge's
            /// own rules allow it (<see cref="CanMergeEnds"/>), that piece is dropped and its two
            /// junctions become one, as for a piece too short to build: the game refuses such a pair
            /// when it checks either road again, and a player can then neither join nor remove them.
            /// </summary>
            public int MergeTouchingJunctions()
            {
                int merges = 0;
                for (int round = 0; round < 6; round++)
                {
                    var live = _pieces.Where(p => !p.Removed).ToArray();
                    var bySubmission = live.ToDictionary(Submission, p => p);
                    var contacts = SurfaceContacts.Find(bySubmission.Keys.ToArray(), s => bySubmission[s].Type.WidthMeters);
                    int before = merges;
                    foreach (SurfaceContacts.Contact c in contacts)
                    {
                        if (c.DepthMetres < DeepContactMetres || !c.AtEndOfA || !c.AtEndOfB || !c.OneJunctionApart) continue;
                        Piece a = bySubmission[c.A], b = bySubmission[c.B];
                        if (a.Removed || b.Removed) continue;
                        Piece? link = new[] { a.StartId, a.EndId }.Where(_nodes.ContainsKey).SelectMany(id => _nodes[id].Pieces)
                            .FirstOrDefault(p => p != a && p != b && !p.Removed && p.StartId != p.EndId
                                && (p.StartId == b.StartId || p.StartId == b.EndId || p.EndId == b.StartId || p.EndId == b.EndId));
                        if (link == null || link.Interchange || _nodes[link.StartId].Degree < 3 || _nodes[link.EndId].Degree < 3) continue;
                        if (!CanMergeEnds(link) || ParallelArms(link).Any()) continue;
                        Node keep = MergeNodes(link, "a " + Metres(link.Length) + " piece between two junctions whose roads' surfaces ran into each other by "
                            + Metres(c.DepthMetres) + " was merged into one junction with the roads at its ends (the game refuses such a pair when it checks them again)");
                        if (IsHighway(link)) _builtByNeighbour.Add(link.Road.Feature);
                        EaseBends(keep.Pieces.ToArray());
                        merges++;
                    }
                    if (merges == before) break;
                }
                return merges;
            }

            /// <summary>
            /// Issue #81: road surfaces that run into a road they share no junction with. The game
            /// refuses such pieces when it checks them again, so a player can neither join nor remove
            /// them. Two remedies, neither moving a junction:
            /// a loose end (it joins nothing) that touches another road is joined to that road's
            /// nearer junction when that is within the merge limit along its own street and 10 m
            /// sideways, else cut back clear of the other road, else left out when it is a service
            /// road; and a service road or track running <see cref="DeepContactMetres"/> or more into a
            /// more important road is left out, with the reason in the report.
            /// </summary>
            public (int Joined, int CutBack, int LeftOut) RelieveContacts()
            {
                int joined = 0, cutBack = 0, leftOut = 0;
                for (int round = 0; round < 6; round++)
                {
                    var live = _pieces.Where(p => !p.Removed).ToArray();
                    var bySubmission = live.ToDictionary(Submission, p => p);
                    var contacts = SurfaceContacts.Find(bySubmission.Keys.ToArray(), s => bySubmission[s].Type.WidthMeters);
                    var touched = new HashSet<Piece>();
                    foreach (SurfaceContacts.Contact c in contacts)
                    {
                        Piece a = bySubmission[c.A], b = bySubmission[c.B];
                        if (touched.Contains(a) || touched.Contains(b)) continue;
                        // A mapped bridge or tunnel is planned on the ground here and raised or lowered later: a road that
                        // touches it in plan passes under or over it. Joining a loose end to its junction left a ground road
                        // 22.8 m in the air at Monaco's La Provencale.
                        if (Graded(a) || Graded(b)) continue;
                        bool done = false;
                        foreach (var (x, y, atEnd) in new[] { (a, b, c.AtEndOfA), (b, a, c.AtEndOfB) })
                        {
                            if (!atEnd || x.Interchange || x.StartId == x.EndId) continue;
                            string endId = Distance(x.A, c.At) <= Distance(x.D, c.At) ? x.StartId : x.EndId;
                            Node loose = _nodes[endId];
                            if (loose.Degree != 1 || loose.OnBoundary) continue;
                            string otherId = endId == x.StartId ? x.EndId : x.StartId;
                            Node target = Distance(_nodes[y.StartId].Position, loose.Position) <= Distance(_nodes[y.EndId].Position, loose.Position) ? _nodes[y.StartId] : _nodes[y.EndId];
                            RoadPoint leaving = Leaving(x, endId);
                            double dx = target.Position.X - loose.Position.X, dz = target.Position.Z - loose.Position.Z;
                            double sideways = Math.Abs(dx * leaving.Z - dz * leaving.X);
                            if (!target.OnBoundary && !target.Pieces.Any(p => p.Interchange) && target.Id != otherId
                                && Distance(loose.Position, target.Position) <= StreetScores.MaximumMergeMove && sideways <= StreetScores.MaximumEndMove
                                && !target.Pieces.Any(p => p.StartId == otherId || p.EndId == otherId)
                                && target.Degree + 1 <= MaximumClusterArms)
                            {
                                double moved = Distance(loose.Position, target.Position);
                                x.MoveEnd(endId, target.Position);
                                if (x.StartId == endId) x.StartId = target.Id; else x.EndId = target.Id;
                                loose.Pieces.Clear();
                                _nodes.Remove(loose.Id);
                                target.Pieces.Add(x);
                                Note(x, "its loose end, which ran into " + y.Road.Feature + " without joining it, was moved " + Metres(moved) + " onto that road's junction");
                                EaseBends(new[] { x });
                                joined++;
                            }
                            else
                            {
                                double cut = c.DepthMetres + 1d;
                                if (x.Length - cut >= Minimum(x, x.Type))
                                {
                                    CutBackEnd(x, endId, cut);
                                    loose.Position = endId == x.StartId ? x.A : x.D;
                                    Note(x, "its loose end, which ran " + Metres(c.DepthMetres) + " into " + y.Road.Feature + " without joining it, was cut back by " + Metres(cut));
                                    cutBack++;
                                }
                                else if (IsMinor(x))
                                {
                                    Remove(x);
                                    Note(x, "a " + Metres(x.Length) + " loose end running " + Metres(c.DepthMetres) + " into " + y.Road.Feature + " without joining it was left out");
                                    leftOut++;
                                }
                                else continue;
                            }
                            touched.Add(a); touched.Add(b);
                            done = true;
                            break;
                        }
                        if (done || c.DepthMetres < DeepContactMetres) continue;
                        Piece? minor = IsMinor(a) && !IsMinor(b) ? a : IsMinor(b) && !IsMinor(a) ? b : null;
                        if (minor == null || minor.Interchange || _nodes[minor.StartId].OnBoundary || _nodes[minor.EndId].OnBoundary) continue;
                        Piece major = minor == a ? b : a;
                        Remove(minor);
                        Note(minor, "a " + Metres(minor.Length) + " piece whose surface ran " + Metres(c.DepthMetres) + " into " + major.Road.Feature
                            + ", which it does not join, was left out (the game refuses both roads when it checks them again)");
                        leftOut++;
                        touched.Add(a); touched.Add(b);
                    }
                    if (touched.Count == 0) break;
                }
                return (joined, cutBack, leftOut);
            }

            private bool Graded(Piece piece) => Facts(piece) is { } f && (f.Grade || f.Level != 0);

            // A service road, driveway, alley or track: the detail that gives way to a street.
            private bool IsMinor(Piece piece) => Facts(piece) is { } f ? f.Class >= RoadClass.Service && !f.Grade : RoadTypeFamilies.Of(piece.Type) == RoadTypeFamily.Alley;

            // Shortens a piece at one end by about the given length, along its own curve.
            private static void CutBackEnd(Piece piece, string endId, double metres)
            {
                double t = Math.Max(0.02, Math.Min(0.9, metres / Math.Max(piece.Length, 1e-6)));
                RoadPoint Lerp(RoadPoint p, RoadPoint q, double u) => new RoadPoint(p.X + (q.X - p.X) * u, p.Z + (q.Z - p.Z) * u);
                if (piece.StartId == endId)
                {
                    // Keep the part from t to 1.
                    RoadPoint ab = Lerp(piece.A, piece.B, t), bc = Lerp(piece.B, piece.C, t), cd = Lerp(piece.C, piece.D, t);
                    RoadPoint abc = Lerp(ab, bc, t), bcd = Lerp(bc, cd, t);
                    piece.A = Lerp(abc, bcd, t); piece.B = bcd; piece.C = cd;
                }
                else
                {
                    // Keep the part from 0 to 1 - t.
                    double u = 1 - t;
                    RoadPoint ab = Lerp(piece.A, piece.B, u), bc = Lerp(piece.B, piece.C, u), cd = Lerp(piece.C, piece.D, u);
                    RoadPoint abc = Lerp(ab, bc, u), bcd = Lerp(bc, cd, u);
                    piece.B = ab; piece.C = abc; piece.D = Lerp(abc, bcd, u);
                }
                piece.Measure();
            }

            private static RoadSubmission Submission(Piece p)
            {
                RoadSubmission r = p.Road;
                return new RoadSubmission(r.Feature, r.SourceId, r.PieceId, p.Type.PrefabId, p.StartId, p.EndId, p.A, p.B, p.C, p.D, r.Name);
            }
        }

        private static RoadPoint Direction(RoadPoint origin, RoadPoint p1, RoadPoint p2, RoadPoint p3)
        {
            foreach (RoadPoint p in new[] { p1, p2, p3 })
            {
                double d = Distance(origin, p);
                if (d > 1e-6) return new RoadPoint((p.X - origin.X) / d, (p.Z - origin.Z) / d);
            }
            return new RoadPoint(0, 0);
        }

        private static RoadPoint Along(RoadPoint origin, RoadPoint direction, double length) =>
            new RoadPoint(origin.X + direction.X * length, origin.Z + direction.Z * length);

        private static RoadPoint[] Samples(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d, int steps)
        {
            var points = new RoadPoint[steps + 1];
            for (int i = 0; i <= steps; i++) points[i] = Evaluate(a, b, c, d, i / (double)steps);
            return points;
        }

        private static double DistanceToPolyline(RoadPoint p, RoadPoint[] line)
        {
            double best = double.MaxValue;
            for (int i = 1; i < line.Length; i++)
            {
                RoadPoint a = line[i - 1], b = line[i];
                double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
                double t = l2 <= 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
                best = Math.Min(best, Distance(p, new RoadPoint(a.X + dx * t, a.Z + dz * t)));
            }
            return best;
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        // "Medium Road" for "RoadPrefab:Medium Road".
        private static string Name(RoadType type)
        {
            int colon = type.PrefabId.IndexOf(':');
            return colon >= 0 ? type.PrefabId.Substring(colon + 1) : type.PrefabId;
        }

        private static string Metres(double v) => v.ToString("0.0", CultureInfo.InvariantCulture) + " m";

        private static double CurveLength(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d)
        {
            const int steps = 16;
            double length = 0, px = a.X, pz = a.Z;
            for (int i = 1; i <= steps; i++)
            {
                RoadPoint p = Evaluate(a, b, c, d, i / (double)steps);
                length += Math.Sqrt((p.X - px) * (p.X - px) + (p.Z - pz) * (p.Z - pz));
                px = p.X; pz = p.Z;
            }
            return length;
        }

        private static RoadPoint Evaluate(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d, double t)
        {
            double u = 1 - t, w0 = u * u * u, w1 = 3 * u * u * t, w2 = 3 * u * t * t, w3 = t * t * t;
            return new RoadPoint(w0 * a.X + w1 * b.X + w2 * c.X + w3 * d.X, w0 * a.Z + w1 * b.Z + w2 * c.Z + w3 * d.Z);
        }
    }
}
