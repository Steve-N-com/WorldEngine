using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Ticket-118: an offline drivability check of the final road plan (what the Mod hands to the game)
    /// against the OpenStreetMap road graph it was cut from. Both sides are reduced to plain graphs
    /// (<see cref="Net"/>); <see cref="Analyze"/> compares them:
    /// (a) planned nodes holding OSM junctions that OSM does not connect (unexpected joins) or connects
    ///     only through a short piece the clean-up collapsed (collapses), with planned vs OSM arm counts;
    /// (b) OSM edges the plan does not cover (lost), OSM junctions whose arms end on different planned
    ///     nodes (split), and planned dead ends OSM does not have;
    /// (c) planned pieces crossing with no shared node and less than <see cref="JoinHeightMetres"/> between
    ///     them, where OSM keeps them apart (the game will join them or refuse one);
    /// (d) one-way pieces reversed or two-way roads made one-way, and planned one-way sinks/sources OSM lacks;
    /// and ranks causes by OSM origin-destination pairs between major-road junctions they break
    /// (each cause's damage applied alone to the OSM graph).
    /// </summary>
    internal static class Drivability
    {
        /// <summary>Two pieces crossing with less height than this between their surfaces are joined (or refused) by the game:
        /// ValidationHelpers.IsOver/IsUnder need surface + HeightRange.min over the other's surface + HeightRange.max (catalogue ranges -2..5 m).</summary>
        public const double JoinHeightMetres = 7d;
        /// <summary>An OSM sample within this distance of a related planned piece is covered.</summary>
        public const double CoverMetres = 15d;
        /// <summary>A planned end within this distance of an OSM node can stand for it (junction merges move ends up to ~16 m).</summary>
        public const double NodeReachMetres = 30d;
        /// <summary>OSM junctions this close along the OSM network may legitimately be collapsed into one planned node.</summary>
        public const double CollapseMetres = 40d;

        private static readonly Regex FeatureSource = new Regex(@"^(?:road|path) (\S+)", RegexOptions.Compiled);

        /// <summary>The drivability inputs from a planned place: the plan's source graph and its final pieces.</summary>
        internal static Net FromPlan(RoadsPlan plan, ImportResult result, RoadCatalogue catalogue)
        {
            CanonicalTransportGraph graph = plan.SourceGraph ?? throw new Exception("no source graph");
            return FromNetwork(plan, result, catalogue, Layer.Roads, graph, plan.SourceContext!, graph.Edges);
        }

        internal static Net FromPaths(PathsPlan paths, ImportResult result, RoadCatalogue catalogue)
        {
            var source = paths.SourceTruth ?? throw new InvalidOperationException("No source graph for Paths.");
            return FromNetwork(paths.Network, result, catalogue, Layer.Paths, source.Graph, source.Context, source.Edges);
        }

        internal static Net FromSource(RoadSource sourceKind, IReadOnlyDictionary<string, int>? levels,
            CanonicalTransportGraph graph, MapCoordinateContext context, IEnumerable<TransportGraphEdge> edges)
        {
            RoadPoint P(LocalCoordinate l) { Cs2HorizontalCoordinate c = context.LocalToCS2(l); return new RoadPoint(c.X, c.Z); }
            var net = new Net { HalfSize = context.GeometryProfile.Cs2WidthMeters / 2d };
            foreach (TransportGraphNode n in graph.Nodes) net.OsmNodes[n.StableId] = P(n.Coordinate);
            string prefix = sourceKind == RoadSource.MapTiles ? "tiles:road:" : "osm:way:";
            foreach (TransportGraphEdge e in edges)
            {
                string highway = e.Classification.StartsWith("highway:", StringComparison.Ordinal) ? e.Classification.Substring(8) : e.Classification;
                string source = prefix + e.SourceWayId.ToString(CultureInfo.InvariantCulture);
                int oneWay = e.Oneway == TransportOnewayDirection.Forward ? 1 : e.Oneway == TransportOnewayDirection.Reverse ? -1
                    : e.Oneway == TransportOnewayDirection.Unspecified && highway == "motorway" ? 1 : 0;
                var line = e.Shape.Select(s => P(s.Coordinate)).ToArray();
                line[0] = net.OsmNodes[e.FromNodeId]; line[line.Length - 1] = net.OsmNodes[e.ToNodeId];
                net.OsmEdges.Add(new OsmEdge
                {
                    Id = e.StableId, SourceId = source, From = e.FromNodeId, To = e.ToNodeId, Line = line, OneWay = oneWay, Highway = highway,
                    Level = levels != null && levels.TryGetValue(source, out int level) ? level : 0, Name = RoadNamesReport.StreetName(e.PrimaryName, e.Reference)
                });
            }
            return net;
        }

        private static Net FromNetwork(RoadsPlan plan, ImportResult result, RoadCatalogue catalogue, Layer layer,
            CanonicalTransportGraph graph, MapCoordinateContext context, IEnumerable<TransportGraphEdge> edges)
        {
            Net net = FromSource(plan.Source, plan.SourceLevels, graph, context, edges);
            var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            TerrainPlan? terrain = result.Plan.Terrain;
            foreach (RoadSubmission s in plan.Submissions)
            {
                const int steps = 16;
                var line = new RoadPoint[steps + 1];
                var heights = new double[steps + 1];
                for (int i = 0; i <= steps; i++)
                {
                    double t = i / (double)steps, u = 1 - t, a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
                    line[i] = new RoadPoint(a * s.Start.X + b * s.Control1.X + c * s.Control2.X + d * s.End.X, a * s.Start.Z + b * s.Control1.Z + c * s.Control2.Z + d * s.End.Z);
                    heights[i] = s.Level != 0 ? s.HeightAt(t) : (terrain?.HeightAt(line[i].X, line[i].Z) ?? 0) + s.StartElevationMetres + (s.EndElevationMetres - s.StartElevationMetres) * t;
                }
                net.Pieces.Add(new Piece
                {
                    SourceId = s.SourceId, Name = s.Name, Start = s.StartEndpoint, End = s.EndEndpoint, Line = line, Heights = heights,
                    OneWay = types.TryGetValue(s.PrefabId, out RoadType? type) && type.OneWay, Level = s.Level, Prefab = s.PrefabId, PieceId = s.PieceId
                });
            }
            foreach (ReportEntry e in result.Report.Layers.Single(l => l.Layer == layer).Entries)
            {
                Match m = FeatureSource.Match(e.Feature);
                if (!m.Success) continue;
                net.Reasons[m.Groups[1].Value] = net.Reasons.TryGetValue(m.Groups[1].Value, out var old) ? (old.Outcome, old.Reason + "; " + e.Reason) : (e.Outcome, e.Reason);
            }
            // Ends on the map border (outside connections) are not dead ends either.
            var border = new HashSet<string>(plan.OutsideConnections.Select(c => c.Endpoint), StringComparer.Ordinal);
            var edgeEnds = new HashSet<string>(plan.MapEdgeEnds.Select(e => e.Endpoint), StringComparer.Ordinal);
            Func<string, bool> baseRule = net.MapEdge;
            net.MapEdge = id => baseRule(id) || edgeEnds.Contains(id) || border.Contains(id);
            return net;
        }

        internal sealed class OsmEdge
        {
            public string Id = "";
            public string SourceId = "";
            public string From = "";
            public string To = "";
            public RoadPoint[] Line = Array.Empty<RoadPoint>();
            /// <summary>1 = only From to To, -1 = only To to From, 0 = both ways.</summary>
            public int OneWay;
            public int Level;
            public string Highway = "";
            public string Name = "";
            public bool Major => Highway.StartsWith("motorway", StringComparison.Ordinal) || Highway.StartsWith("trunk", StringComparison.Ordinal)
                || Highway.StartsWith("primary", StringComparison.Ordinal) || Highway.StartsWith("secondary", StringComparison.Ordinal);
        }

        internal sealed class Piece
        {
            public string SourceId = "";
            public string Name = "";
            public string Start = "";
            public string End = "";
            /// <summary>Samples along the planned curve, start to end.</summary>
            public RoadPoint[] Line = Array.Empty<RoadPoint>();
            /// <summary>Road surface height at each sample (sea-level metres), or null when unknown.</summary>
            public double[]? Heights;
            public bool OneWay;
            public int Level;
            public string Prefab = "";
            public string PieceId = "";
        }

        internal sealed class Net
        {
            public Dictionary<string, RoadPoint> OsmNodes = new Dictionary<string, RoadPoint>(StringComparer.Ordinal);
            public List<OsmEdge> OsmEdges = new List<OsmEdge>();
            public List<Piece> Pieces = new List<Piece>();
            /// <summary>Report outcome and reason by source id.</summary>
            public Dictionary<string, (Outcome Outcome, string Reason)> Reasons = new Dictionary<string, (Outcome, string)>(StringComparer.Ordinal);
            /// <summary>Planned endpoint ids that end at the map edge or border (not dead ends).</summary>
            /// <summary>Half the playable width; positions within <see cref="EdgeBandMetres"/> of it are left out of the check (the plan cuts roads there on purpose).</summary>
            public double HalfSize = double.MaxValue;
            public const double EdgeBandMetres = 40d;
            public bool NearEdge(RoadPoint p) => Math.Max(Math.Abs(p.X), Math.Abs(p.Z)) > HalfSize - EdgeBandMetres;
            public Func<string, bool> MapEdge =id => id.StartsWith("map-edge:", StringComparison.Ordinal) || id.IndexOf(":boundary:", StringComparison.Ordinal) >= 0 || id.StartsWith("border:", StringComparison.Ordinal);
        }

        internal sealed class Incident
        {
            public string Kind = "";
            public string Key = "";
            public string Cause = "";
            public RoadPoint At;
            public string Text = "";
        }

        internal sealed class Result
        {
            public List<Incident> Incidents = new List<Incident>();
            public int OsmEdges, OsmJunctions, Anchors;
            public long OdOsm, OdPlanKept, OdPlanSpurious;
            public long HighwayOdLost, HighwayOdOsm;
            public Dictionary<string, long> OdLostByCause = new Dictionary<string, long>(StringComparer.Ordinal);
            /// <summary>Plan-only pairs that linking the OSM nodes of one cause's unexpected joins also creates.</summary>
            public Dictionary<string, long> OdSpuriousByCause = new Dictionary<string, long>(StringComparer.Ordinal);
            public long OdLostAllDamage;
            /// <summary>Plan-only pairs each unexpected join alone creates, worst first.</summary>
            public List<(long, string)> SpuriousByJoin = new List<(long, string)>();
            /// <summary>Anchors losing origin-destination pairs in the plan, worst first, described.</summary>
            public List<(int, string)> Stranded = new List<(int, string)>();
            public IEnumerable<Incident> Of(string kind) => Incidents.Where(i => i.Kind == kind);
            public int Count(string kind) => Incidents.Count(i => i.Kind == kind);
        }

        // Incident kinds.
        public const string LostEdge = "lost edge";
        public const string Split = "split junction";
        public const string Replaced = "left out but its ends still linked (not counted as lost)";
        public const string DeadEnd = "dead end created";
        public const string Join = "unexpected join";
        public const string Collapse = "collapsed junctions";
        public const string GradeJoin = "grade crossing";
        public const string Reversed = "one-way reversed";
        public const string LostDirection = "two-way made one-way";
        public const string Sink = "one-way sink or source";

        // ---- causes, read from the report notes of the roads involved ----
        private static readonly (string Cause, string[] Keys)[] LossCauses =
        {
            ("water cut (RoadsFinish)", new[] { "crosses water", "through the sea", "below sea level" }),
            ("map edge cut (RoadsFinish)", new[] { "cut at the map edge", "map edge" }),
            ("bridge/tunnel left out (Bridges)", new[] { "needs a ramp", "too steep", "ramp could not", "no way to the surface", "is a loop", "own crossings", "ramp would have to", "tunnel network" }),
            ("short dead end left out (RoadsCleanup.PreCheck)", new[] { "dead end piece is shorter" }),
            ("short piece left out (RoadsCleanup.PreCheck)", new[] { "shorter than CS2 can build" }),
            ("tight bend left out (RoadsCleanup.PreCheckBends)", new[] { "tighter than half the width of any road type" }),
            ("piece lost in junction merge (RoadsCleanup.MergeFrom)", new[] { "whose two junctions were merged into one was left out" }),
            ("service road alongside another left out (RoadsCleanup.LeaveOutParallelArms)", new[] { "alongside another road" }),
            ("turn channel left out (TurnChannels)", new[] { "turn channel" }),
            ("roundabout ring collapsed (RoundaboutCollapse)", new[] { "roundabout" }),
            ("stacked pieces joined (RoadsCleanup.JoinStackedPieces)", new[] { "on top of it between the same two junctions", "ran on top of" }),
            ("divided road merged (DividedRoads.Merge)", new[] { "merged with its opposite carriageway", "onto a merged divided road", "meeting service" }),
            ("raised decks merged (DividedRoads.MergeRaised)", new[] { "raised carriageway beside it" }),
            ("short piece absorbed (RoadsCleanup.AbsorbShortPieces)", new[] { "absorbed", "joined to the next piece" }),
            ("junction merge (RoadsCleanup.MergeFrom)", new[] { "merged into one junction", "onto a merged junction" }),
            ("not selected / not readable (RoadSelection, RoadsLayer)", new[] { "no road type in the game fits", "could not be read", "lie at one position", "lies entirely outside" }),
        };

        private static readonly string[] JoinOrder =
        {
            "raised decks merged (DividedRoads.MergeRaised)", "divided road merged (DividedRoads.Merge)", "stacked pieces joined (RoadsCleanup.JoinStackedPieces)",
            "short piece absorbed (RoadsCleanup.AbsorbShortPieces)", "junction merge (RoadsCleanup.MergeFrom)", "roundabout ring collapsed (RoundaboutCollapse)", "turn channel left out (TurnChannels)",
        };

        public const string Unexplained = "no report note (unexplained)";

        /// <summary>Every cause named in a road's report reason, in <see cref="LossCauses"/> order.</summary>
        public static IEnumerable<string> CausesOf(string reason) =>
            LossCauses.Where(c => c.Keys.Any(k => reason.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)).Select(c => c.Cause);

        private static string LossCause(Net net, IEnumerable<string> sources)
        {
            var causes = sources.Distinct().SelectMany(s => net.Reasons.TryGetValue(s, out var r) ? CausesOf(r.Reason) : Enumerable.Empty<string>()).ToList();
            foreach (var c in LossCauses) if (causes.Contains(c.Cause)) return c.Cause;
            return Unexplained;
        }

        private static string JoinCause(Net net, IEnumerable<string> sources)
        {
            var causes = sources.Distinct().SelectMany(s => net.Reasons.TryGetValue(s, out var r) ? CausesOf(r.Reason) : Enumerable.Empty<string>()).ToList();
            foreach (string c in JoinOrder) if (causes.Contains(c)) return c;
            return causes.FirstOrDefault() ?? Unexplained;
        }

        private static readonly Regex Mention = new Regex(@"(osm:way:\d+|tiles:road:\d+)", RegexOptions.Compiled);

        public static Result Analyze(Net net, bool attributeOds = true, bool attributeJoins = true, string? routeTrace = null)
        {
            var result = new Result { OsmEdges = net.OsmEdges.Count };
            var grid = new Grid(25d);
            for (int i = 0; i < net.Pieces.Count; i++) foreach (RoadPoint p in Densify(net.Pieces[i].Line, 10d)) grid.Add(p, i);
            var bySource = net.Pieces.Select((p, i) => (p, i)).ToLookup(x => x.p.SourceId, x => x.i, StringComparer.Ordinal);
            var byName = net.Pieces.Select((p, i) => (p, i)).Where(x => x.p.Name.Length != 0).ToLookup(x => x.p.Name, x => x.i, StringComparer.Ordinal);
            // Roads that name each other in their report notes (absorbed into, joined with, ...).
            var mentions = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var kv in net.Reasons)
                foreach (string note in kv.Value.Reason.Split(new[] { "; " }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (note.StartsWith("crosses ", StringComparison.Ordinal) && note.EndsWith(" without a junction", StringComparison.Ordinal)) continue;
                    foreach (Match m in Mention.Matches(note))
                    {
                        if (m.Value == kv.Key) continue;
                        Add(mentions, kv.Key, m.Value); Add(mentions, m.Value, kv.Key);
                    }
                }

            // Planned endpoints.
            var endPos = new Dictionary<string, RoadPoint>(StringComparer.Ordinal);
            var endPieces = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int i = 0; i < net.Pieces.Count; i++)
            {
                Piece p = net.Pieces[i];
                endPos[p.Start] = p.Line[0]; endPos[p.End] = p.Line[p.Line.Length - 1];
                Add(endPieces, p.Start, i); Add(endPieces, p.End, i);
            }
            var endGrid = new Grid(NodeReachMetres);
            foreach (var kv in endPos) endGrid.Add(kv.Value, kv.Key);

            // OSM graph.
            var osmAt = new Dictionary<string, List<OsmEdge>>(StringComparer.Ordinal);
            foreach (OsmEdge e in net.OsmEdges) { Add(osmAt, e.From, e); Add(osmAt, e.To, e); }
            int Degree(string n) => osmAt.TryGetValue(n, out var l) ? l.Count : 0;

            bool Related(OsmEdge e, Piece p) =>
                p.SourceId == e.SourceId || (e.Name.Length != 0 && p.Name == e.Name)
                || (mentions.TryGetValue(e.SourceId, out var set) && set.Contains(p.SourceId));

            // (b) coverage of every OSM edge.
            var lost = new HashSet<OsmEdge>();
            var wholly = new HashSet<OsmEdge>();
            foreach (OsmEdge e in net.OsmEdges)
            {
                RoadPoint[] samples = Densify(e.Line, 4d);
                double length = Length(e.Line);
                bool[] covered = samples.Select(s => grid.Near(s, CoverMetres).Any(i => Related(e, net.Pieces[i]) && Dist(s, net.Pieces[i].Line) <= CoverMetres)).ToArray();
                if (!covered.Any(c => c)) { lost.Add(e); wholly.Add(e); continue; }
                double run = 0, longest = 0, along = 0;
                for (int k = 0; k < samples.Length; k++)
                {
                    if (k > 0) along += D(samples[k - 1], samples[k]);
                    bool interior = along > 20d && length - along > 20d;
                    if (interior && !covered[k]) { run += 4d; longest = Math.Max(longest, run); } else run = 0;
                }
                if (longest > 24d) lost.Add(e);
            }
            lost.RemoveWhere(e => e.Line.Any(net.NearEdge));
            // Planned endpoint standing for each (OSM node, arm).
            var mapped = new Dictionary<(string Node, OsmEdge Arm), string>();
            foreach (OsmEdge e in net.OsmEdges)
            {
                if (wholly.Contains(e)) continue;
                foreach (string n in new[] { e.From, e.To })
                {
                    RoadPoint at = net.OsmNodes[n];
                    string? best = null; double bestD = double.MaxValue; bool bestJoint = true, bestOwn = false;
                    foreach (string id in endGrid.NearIds(at, NodeReachMetres))
                    {
                        if (!endPieces[id].Any(i => Related(e, net.Pieces[i]))) continue;
                        double d = D(at, endPos[id]);
                        if (d > NodeReachMetres) continue;
                        // An end of the arm's own way first (ticket #119: not the opposite carriageway's
                        // end of the same name nearby when a turn channel left out made the own end look like a joint).
                        bool own = endPieces[id].Any(i => net.Pieces[i].SourceId == e.SourceId);
                        bool joint = endPieces[id].Count == 2 && Degree(n) != 2;
                        if ((own && !bestOwn) || (own == bestOwn && ((bestJoint && !joint) || (joint == bestJoint && d < bestD)))) { best = id; bestD = d; bestJoint = joint; bestOwn = own; }
                    }
                    if (best != null) mapped[(n, e)] = best;
                }
            }

            // Undirected planned graph with lengths, for "close enough" checks.
            var planAdj = new Dictionary<string, List<(string, double)>>(StringComparer.Ordinal);
            foreach (Piece p in net.Pieces)
            {
                double l = Length(p.Line);
                Add(planAdj, p.Start, (p.End, l)); Add(planAdj, p.End, (p.Start, l));
            }
            bool PlanClose(string a, string b, double limit) => a == b || Within(planAdj, a, limit).ContainsKey(b);

            List<string> MappedAt(string node, OsmEdge except) => mapped.Where(kv => kv.Key.Node == node && kv.Key.Arm != except).Select(kv => kv.Value).Distinct().ToList();

            foreach (OsmEdge e in lost.ToList())
            {
                // A piece left out whose two ends the plan still links closely (turn channel, absorbed piece,
                // cross-link of a merged divided road) is replaced, not lost.
                if (!wholly.Contains(e)) continue;
                var a = MappedAt(e.From, e); var b = MappedAt(e.To, e);
                double reach = Length(e.Line) + CollapseMetres;
                if (a.Count == 0 || b.Count == 0 || !a.Any(x => b.Any(y => PlanClose(x, y, reach)))) continue;
                lost.Remove(e);
                result.Incidents.Add(new Incident { Kind = Replaced, Cause = LossCause(net, new[] { e.SourceId }), At = e.Line[e.Line.Length / 2], Text = e.SourceId + " " + e.Highway + " " + Length(e.Line).ToString("0", CultureInfo.InvariantCulture) + " m" });
            }
            foreach (OsmEdge e in lost)
                result.Incidents.Add(new Incident
                {
                    Kind = LostEdge, Key = e.Id, Cause = LossCause(net, new[] { e.SourceId }), At = e.Line[e.Line.Length / 2],
                    Text = e.SourceId + " " + e.Highway + (e.Name.Length != 0 ? " " + e.Name : "") + " " + Length(e.Line).ToString("0", CultureInfo.InvariantCulture) + " m" + (wholly.Contains(e) ? "" : " (in part)")
                });

            // (b) splits at OSM junctions.
            var splits = new Dictionary<string, Dictionary<OsmEdge, int>>(StringComparer.Ordinal);
            foreach (var kv in osmAt)
            {
                string n = kv.Key;
                if (kv.Value.Count < 3) continue;
                result.OsmJunctions++;
                var arms = kv.Value.Distinct().ToList();
                var ends = new List<string>();
                var group = new Dictionary<OsmEdge, int>();
                var missing = new List<OsmEdge>();
                foreach (OsmEdge arm in arms)
                {
                    if (!mapped.TryGetValue((n, arm), out string? id)) { group[arm] = -1; missing.Add(arm); continue; }
                    int g = ends.FindIndex(x => PlanClose(x, id, CollapseMetres));
                    if (g < 0) { ends.Add(id); g = ends.Count - 1; }
                    group[arm] = g;
                }
                // Arms wholly lost are counted as lost edges; arms lost only at this end are a split.
                var missingHere = missing.Where(a => !wholly.Contains(a)).ToList();
                if (ends.Count <= 1 && missingHere.Count == 0) continue;
                if (net.NearEdge(net.OsmNodes[n])) continue;
                splits[n] = group;
                string cause = LossCause(net, missingHere.Count > 0 ? missingHere.Select(a => a.SourceId) : arms.Select(a => a.SourceId));
                result.Incidents.Add(new Incident
                {
                    Kind = Split, Key = n, Cause = cause, At = net.OsmNodes[n],
                    Text = n + ": " + arms.Count + " OSM arms on " + ends.Count + " planned nodes" + (missingHere.Count > 0 ? ", " + missingHere.Count + " arm(s) ending short (" + string.Join(", ", missingHere.Select(a => a.SourceId).Distinct()) + ")" : "")
                        + "; ways " + string.Join(", ", arms.Select(a => a.SourceId).Distinct())
                });
            }

            // (b) dead ends the plan has and OSM does not.
            var osmNodeGrid = new Grid(NodeReachMetres);
            foreach (var kv in net.OsmNodes) osmNodeGrid.Add(kv.Value, kv.Key);
            foreach (var kv in endPieces)
            {
                if (kv.Value.Count != 1 || net.MapEdge(kv.Key) || net.NearEdge(endPos[kv.Key])) continue;
                Piece p = net.Pieces[kv.Value[0]];
                RoadPoint at = endPos[kv.Key];
                string? osm = osmNodeGrid.NearIds(at, NodeReachMetres).Where(id => osmAt.ContainsKey(id) && osmAt[id].Any(e => Related(e, p)))
                    .OrderBy(id => D(at, net.OsmNodes[id])).FirstOrDefault();
                if (osm != null && Degree(osm) == 1) continue;
                var sources = new List<string> { p.SourceId };
                if (osm != null) sources.AddRange(osmAt[osm].Select(e => e.SourceId));
                result.Incidents.Add(new Incident
                {
                    Kind = DeadEnd, Cause = LossCause(net, sources), At = at,
                    Text = p.SourceId + " ends at " + kv.Key + (osm == null ? " (no OSM node within " + NodeReachMetres + " m: cut inside a way)" : " where OSM node " + osm + " has " + Degree(osm) + " arms")
                });
            }

            // (a) planned nodes standing for OSM nodes that OSM keeps apart.
            var osmAdj = new Dictionary<string, List<(string, double)>>(StringComparer.Ordinal);
            foreach (OsmEdge e in net.OsmEdges) { double l = Length(e.Line); Add(osmAdj, e.From, (e.To, l)); Add(osmAdj, e.To, (e.From, l)); }
            var joins = new List<(string Cause, List<string> Nodes)>();
            foreach (var g in mapped.GroupBy(kv => kv.Value, kv => kv.Key.Node))
            {
                var nodes = g.Distinct().ToList();
                if (nodes.Count < 2 || net.NearEdge(endPos[g.Key])) continue;
                // Groups of OSM nodes within the collapse distance along OSM.
                var groups = new List<List<string>>();
                foreach (string n in nodes)
                {
                    var near = Within(osmAdj, n, CollapseMetres);
                    var hit = groups.Where(gr => gr.Any(x => near.ContainsKey(x))).ToList();
                    var merged = new List<string> { n };
                    foreach (var h in hit) { merged.AddRange(h); groups.Remove(h); }
                    groups.Add(merged);
                }
                var arms = endPieces[g.Key].Select(i => net.Pieces[i]).ToList();
                int planDegree = arms.Count;
                int osmDegree = nodes.Max(Degree);
                var sources = arms.Select(a => a.SourceId).Concat(nodes.SelectMany(n => osmAt[n].Select(e => e.SourceId))).ToList();
                var levels = nodes.SelectMany(n => osmAt[n].Select(e => e.Level)).Distinct().ToList();
                if (groups.Count > 1) joins.Add((JoinCause(net, sources), nodes));
                bool grade = groups.Count > 1 && groups.Select(gr => gr.SelectMany(n => osmAt[n].Select(e => e.Level)).Max()).Distinct().Count() > 1;
                result.Incidents.Add(new Incident
                {
                    Kind = groups.Count > 1 ? Join : Collapse,
                    Cause = JoinCause(net, sources),
                    At = endPos[g.Key],
                    Text = g.Key + ": " + planDegree + " planned arms vs " + osmDegree + " at the busiest of " + nodes.Count + " OSM nodes"
                        + (groups.Count > 1 ? " in " + groups.Count + " groups not linked within " + CollapseMetres + " m along OSM" + (grade ? " (different OSM levels: " + string.Join("/", levels) + ")" : "") : "")
                        + "; ways " + string.Join(", ", arms.Select(a => a.SourceId).Distinct())
                });
            }

            // (c) crossings with no shared node and too little height between them.
            var seen = new HashSet<(int, int)>();
            var sourcesAt = net.OsmEdges.GroupBy(e => e.SourceId).ToDictionary(gr => gr.Key, gr => new HashSet<string>(gr.SelectMany(e => new[] { e.From, e.To }), StringComparer.Ordinal), StringComparer.Ordinal);
            var levelOf = net.OsmEdges.GroupBy(e => e.SourceId).ToDictionary(gr => gr.Key, gr => gr.Max(e => Math.Abs(e.Level)) == 0 ? 0 : gr.First(e => e.Level != 0).Level, StringComparer.Ordinal);
            for (int i = 0; i < net.Pieces.Count; i++)
            {
                Piece a = net.Pieces[i];
                var near = new HashSet<int>();
                foreach (RoadPoint s in a.Line) near.UnionWith(grid.Near(s, 30d));
                foreach (int j in near)
                {
                    if (j <= i || !seen.Add((i, j))) continue;
                    Piece b = net.Pieces[j];
                    if (a.Start == b.Start || a.Start == b.End || a.End == b.Start || a.End == b.End) continue;
                    if (!Intersect(a.Line, b.Line, out RoadPoint at, out double ta, out double tb)) continue;
                    // Not at an end of either (pieces meeting at a node next door).
                    if (Math.Min(D(at, a.Line[0]), D(at, a.Line[a.Line.Length - 1])) < 3d || Math.Min(D(at, b.Line[0]), D(at, b.Line[b.Line.Length - 1])) < 3d) continue;
                    double gap = a.Heights != null && b.Heights != null ? Math.Abs(Sample(a.Heights, ta) - Sample(b.Heights, tb)) : (a.Level == b.Level ? 0 : 99);
                    if (gap >= JoinHeightMetres) continue;
                    bool osmJunction = sourcesAt.TryGetValue(a.SourceId, out var na) && sourcesAt.TryGetValue(b.SourceId, out var nb)
                        && na.Intersect(nb).Any(n => D(net.OsmNodes[n], at) < CollapseMetres);
                    int la = levelOf.TryGetValue(a.SourceId, out int x) ? x : 0, lb = levelOf.TryGetValue(b.SourceId, out int y) ? y : 0;
                    string cause = osmJunction ? "OSM joins them here: the planned junction moved (see splits)"
                        : la != lb ? (a.Level == 0 && b.Level == 0 ? "OSM grade-separated, both planned at ground" : "OSM grade-separated, planned too close in height (Bridges)")
                        : "same OSM level, crossing without a shared OSM node";
                    result.Incidents.Add(new Incident
                    {
                        Kind = GradeJoin, Cause = cause, At = at,
                        Text = a.SourceId + " (L" + a.Level + ", OSM " + la + ") x " + b.SourceId + " (L" + b.Level + ", OSM " + lb + ") " + gap.ToString("0.0", CultureInfo.InvariantCulture) + " m apart"
                    });
                }
            }

            // (d) directions.
            var reversedEdges = new HashSet<OsmEdge>();
            var lostDirection = new Dictionary<OsmEdge, int>();
            // Each planned piece stands for the OSM edge of its way it follows most closely (ticket-120): a way
            // looping back on itself (one-way drop-off loops) has pieces running both ways side by side, and a piece
            // of the other leg is not a reversal of this one.
            var edgesOfSource = net.OsmEdges.ToLookup(e => e.SourceId, StringComparer.Ordinal);
            var standsFor = new Dictionary<int, OsmEdge>();
            for (int i = 0; i < net.Pieces.Count; i++)
            {
                Piece p = net.Pieces[i];
                OsmEdge? best = null; double bestD = double.MaxValue;
                foreach (OsmEdge e in edgesOfSource[p.SourceId])
                {
                    double d = p.Line.Average(s => Dist(s, e.Line));
                    if (d < bestD) { bestD = d; best = e; }
                }
                if (best != null) standsFor[i] = best;
            }
            foreach (OsmEdge e in net.OsmEdges)
            {
                if (wholly.Contains(e)) continue;
                RoadPoint[] samples = Densify(e.Line, 8d);
                var own = new HashSet<int>();
                foreach (RoadPoint s in samples) foreach (int i in grid.Near(s, CoverMetres)) if (net.Pieces[i].SourceId == e.SourceId && Dist(s, net.Pieces[i].Line) <= CoverMetres && standsFor.TryGetValue(i, out OsmEdge? f) && f == e) own.Add(i);
                if (own.Count == 0) continue;
                int forward = 0, backward = 0, both = 0;
                foreach (int i in own)
                {
                    Piece p = net.Pieces[i];
                    if (!p.OneWay) { both++; continue; }
                    double dot = Along(e.Line, p.Line);
                    if (dot >= 0) forward++; else backward++;
                }
                if (e.OneWay != 0)
                {
                    int against = e.OneWay > 0 ? backward : forward;
                    if (against > 0 && against >= (e.OneWay > 0 ? forward : backward))
                    {
                        reversedEdges.Add(e);
                        result.Incidents.Add(new Incident { Kind = Reversed, Cause = LossCause(net, new[] { e.SourceId }), At = e.Line[e.Line.Length / 2], Text = e.SourceId + " " + e.Highway + " " + e.Name });
                    }
                }
                else if (both == 0 && (forward > 0) != (backward > 0))
                {
                    lostDirection[e] = forward > 0 ? 1 : -1;
                    result.Incidents.Add(new Incident { Kind = LostDirection, Cause = LossCause(net, new[] { e.SourceId }), At = e.Line[e.Line.Length / 2], Text = e.SourceId + " " + e.Highway + " " + e.Name });
                }
            }
            // One-way sinks (arrive, cannot leave) and sources in the plan that OSM does not have nearby.
            var osmSinks = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kv in osmAt)
            {
                if (kv.Value.Count < 1) continue;
                int inn = 0, outn = 0;
                foreach (OsmEdge e in kv.Value)
                {
                    int dir = e.OneWay; bool from = e.From == kv.Key;
                    if (dir == 0) { inn++; outn++; } else if ((dir > 0) == from) outn++; else inn++;
                }
                if (inn == 0 || outn == 0) osmSinks.Add(kv.Key);
            }
            foreach (var kv in endPieces)
            {
                if (net.MapEdge(kv.Key) || net.NearEdge(endPos[kv.Key])) continue;
                int inn = 0, outn = 0;
                foreach (int i in kv.Value)
                {
                    Piece p = net.Pieces[i];
                    if (!p.OneWay) { inn++; outn++; } else if (p.Start == kv.Key) outn++; else inn++;
                    if (p.Start == p.End) { inn++; outn++; }
                }
                if (inn != 0 && outn != 0) continue;
                RoadPoint at = endPos[kv.Key];
                if (osmNodeGrid.NearIds(at, NodeReachMetres).Any(id => osmSinks.Contains(id) && D(net.OsmNodes[id], at) <= NodeReachMetres)) continue;
                var sources = kv.Value.Select(i => net.Pieces[i].SourceId).ToList();
                result.Incidents.Add(new Incident { Kind = Sink, Cause = LossCause(net, sources), At = at, Text = kv.Key + (inn == 0 ? ": one-way pieces only leave" : ": one-way pieces only arrive") + "; ways " + string.Join(", ", sources.Distinct()) });
            }

            // Origin-destination pairs between major-road junctions.
            var anchors = osmAt.Where(kv => kv.Value.Count >= 3 && kv.Value.Any(e => e.Major && !e.Highway.EndsWith("_link", StringComparison.Ordinal)) && kv.Value.All(e => !e.Line.Any(net.NearEdge)))
                .Select(kv => kv.Key).OrderBy(Hash).Take(300).ToList();
            result.Anchors = anchors.Count;
            // Roads through the edge band are left out of both graphs: the plan cuts them there on purpose and a loop
            // closing outside the map must not count as a route either side.
            var inner = net.OsmEdges.Where(e => !e.Line.Any(net.NearEdge)).ToList();
            var osmGraph = Directed(inner, null, null, null, null);
            var osmReach = Reach(osmGraph, anchors.ToDictionary(a => a, a => a, StringComparer.Ordinal));
            result.OdOsm = osmReach.Sum(r => (long)r.Value.Count);
            // The plan: each anchor at the planned node of its major arm.
            var planGraph = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (Piece p in net.Pieces.Where(p => !p.Line.Any(net.NearEdge)))
            {
                Add(planGraph, p.Start, p.End);
                if (!p.OneWay) Add(planGraph, p.End, p.Start);
            }
            var planAnchor = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string a in anchors)
            {
                // The planned node of its arms with the most ways meeting (a merged junction may leave an arm on a
                // one-way stub); failing that the nearest planned end of a piece of one of its roads within 80 m.
                string? best = osmAt[a].Where(e => mapped.ContainsKey((a, e))).Select(e => mapped[(a, e)]).OrderByDescending(id => endPieces[id].Count).FirstOrDefault();
                if (best == null)
                    best = endGrid.NearIds(net.OsmNodes[a], 80d).Where(id => D(endPos[id], net.OsmNodes[a]) <= 80d && endPieces[id].Any(i => osmAt[a].Any(e => Related(e, net.Pieces[i]))))
                        .OrderBy(id => D(endPos[id], net.OsmNodes[a])).FirstOrDefault();
                if (best != null) planAnchor[a] = best;
            }
            var planReach = Reach(planGraph, planAnchor);
            var highwayAnchors = new HashSet<string>(anchors.Where(a => osmAt[a].Any(e => e.Highway == "motorway" || e.Highway == "motorway_link"
                || (e.Highway == "trunk" || e.Highway == "trunk_link") && e.OneWay != 0)), StringComparer.Ordinal);

            if (!string.IsNullOrEmpty(routeTrace))
            {
                using var writer = new System.IO.StreamWriter(routeTrace);
                foreach (var a in anchors)
                {
                    writer.WriteLine($"anchor\t{a}\t{(planAnchor.TryGetValue(a, out var anchor) ? anchor : null)}\t{(highwayAnchors.Contains(a) ? 1 : 0)}\t{net.OsmNodes[a]}");
                    foreach (var b in osmReach[a])
                        if (!planReach.TryGetValue(a, out var reachable) || !reachable.Contains(b)) writer.WriteLine($"lost\t{a}\t{b}");
                }
                foreach (var p in net.Pieces.Where(p => !p.Line.Any(net.NearEdge)))
                    writer.WriteLine(FormattableString.Invariant($"edge\t{p.Start}\t{p.End}\t{Length(p.Line)}\t{(p.OneWay ? 1 : 0)}\t{p.SourceId}\t{p.Line[0]}\t{p.Line[p.Line.Length - 1]}"));
                foreach (var e in inner)
                    writer.WriteLine(FormattableString.Invariant($"source\t{e.From}\t{e.To}\t{Length(e.Line)}\t{e.OneWay}\t{e.SourceId}\t{e.Id}\t{e.Highway}\t{e.Name}"));
                foreach (var item in net.Reasons)
                    writer.WriteLine($"reason\t{item.Key}\t{item.Value.Outcome}\t{item.Value.Reason}");
            }
            foreach (string a in anchors)
            {
                var po = osmReach[a];
                var pp = planReach.TryGetValue(a, out var r) ? r : new HashSet<string>();
                int kept = po.Count(b => pp.Contains(b)), reachedBy = anchors.Count(b => osmReach[b].Contains(a) && planReach.TryGetValue(b, out var rb) && rb.Contains(a));
                result.OdPlanKept += kept;
                result.HighwayOdOsm += highwayAnchors.Contains(a) ? po.Count : po.Count(highwayAnchors.Contains);
                result.HighwayOdLost += highwayAnchors.Contains(a) ? po.Count - kept : po.Count(b => highwayAnchors.Contains(b) && !pp.Contains(b));
                result.OdPlanSpurious += pp.Count(b => !po.Contains(b));
                int lostHere = po.Count - kept + anchors.Count(b => osmReach[b].Contains(a)) - reachedBy;
                if (lostHere > 0)
                    result.Stranded.Add((lostHere, a + " at " + net.OsmNodes[a] + " on " + string.Join(", ", osmAt[a].Select(e => e.SourceId + " " + e.Highway).Distinct())
                        + (planAnchor.TryGetValue(a, out string? pe) ? " -> planned " + pe + " (" + (planGraph.TryGetValue(pe, out var outs) ? outs.Count : 0) + " ways out)" : " -> no planned node")
                        + ": loses " + (po.Count - kept) + " destinations, " + (anchors.Count(b => osmReach[b].Contains(a)) - reachedBy) + " origins"));
            }
            result.Stranded.Sort((x, y) => y.Item1.CompareTo(x.Item1));
            if (!attributeOds) return result;
            // Damage by cause applied alone to the OSM graph.
            var causes = result.Incidents.Where(i => i.Kind == LostEdge || i.Kind == Split).Select(i => i.Cause).Distinct().ToList();
            var edgeCause = lost.ToDictionary(e => e, e => LossCause(net, new[] { e.SourceId }));
            var splitCause = result.Of(Split).ToDictionary(i => i.Key, i => i.Cause, StringComparer.Ordinal);
            long LostWith(Func<string, bool> take, bool directions)
            {
                var g = Directed(inner, e => edgeCause.TryGetValue(e, out string? c) && take(c),
                    n => splits.ContainsKey(n) && (splitCause.TryGetValue(n, out string? c) ? take(c) : take(Unexplained)) ? splits[n] : null,
                    directions ? reversedEdges : null, directions ? lostDirection : null);
                // A split anchor sits on its group with the most arms, as the plan anchor does.
                string AnchorKey(string a)
                {
                    var sp = splits.ContainsKey(a) && (splitCause.TryGetValue(a, out string? c) ? take(c) : take(Unexplained)) ? splits[a] : null;
                    OsmEdge arm = sp == null ? osmAt[a][0]
                        : osmAt[a].OrderByDescending(e => sp.TryGetValue(e, out int g) && g >= 0 ? osmAt[a].Count(o => sp.TryGetValue(o, out int h) && h == g) : 0).First();
                    return NodeKey(a, sp, arm);
                }
                var anchorNode = anchors.ToDictionary(a => a, AnchorKey, StringComparer.Ordinal);
                var reach = Reach(g, anchorNode);
                // Only pairs the plan really loses count: the damage model alone can strand a junction whose arms the
                // plan rebuilt on a merged node.
                return anchors.Sum(a => (long)osmReach[a].Count(b => !(reach.TryGetValue(a, out var set) && set.Contains(b))
                    && !(planReach.TryGetValue(a, out var pr) && pr.Contains(b))));
            }
            foreach (string c in causes) result.OdLostByCause[c] = LostWith(x => x == c, false);
            result.OdLostByCause["direction (reversed / made one-way)"] = LostWith(x => false, true);
            result.OdLostAllDamage = LostWith(x => true, true);
            if (!attributeJoins) return result;
            // Wrong links: the OSM graph plus one cause's joins (their OSM nodes made one), counting new pairs the plan also has.
            foreach (string c in joins.Select(j => j.Cause).Distinct())
            {
                var g = Directed(inner, null, null, null, null);
                foreach (var j in joins.Where(j => j.Cause == c))
                    foreach (string x in j.Nodes) foreach (string y in j.Nodes) if (x != y) Add(g, x, y);
                var reach = Reach(g, anchors.ToDictionary(a => a, a => a, StringComparer.Ordinal));
                result.OdSpuriousByCause[c] = anchors.Sum(a => (long)reach[a].Count(b => !osmReach[a].Contains(b) && planReach.TryGetValue(a, out var pr) && pr.Contains(b)));
            }
            // The same for each join alone, the worst named in the summary (ticket #119).
            foreach (var j in joins)
            {
                var g = Directed(inner, null, null, null, null);
                foreach (string x in j.Nodes) foreach (string y in j.Nodes) if (x != y) Add(g, x, y);
                var reach = Reach(g, anchors.ToDictionary(a => a, a => a, StringComparer.Ordinal));
                long n = anchors.Sum(a => (long)reach[a].Count(b => !osmReach[a].Contains(b) && planReach.TryGetValue(a, out var pr) && pr.Contains(b)));
                if (n > 0) result.SpuriousByJoin.Add((n, j.Cause + ": OSM nodes " + string.Join(", ", j.Nodes)));
            }
            result.SpuriousByJoin.Sort((x, y) => y.Item1.CompareTo(x.Item1));
            return result;
        }

        // A node key in the damaged OSM graph: the node, or "node#group" for an arm of a split junction.
        private static string NodeKey(string node, Dictionary<OsmEdge, int>? split, OsmEdge arm) =>
            split == null ? node : node + "#" + (split.TryGetValue(arm, out int g) ? g : -1).ToString(CultureInfo.InvariantCulture) + (split.TryGetValue(arm, out int h) && h < 0 ? ":" + arm.Id : "");

        private static Dictionary<string, List<string>> Directed(List<OsmEdge> edges, Func<OsmEdge, bool>? removed, Func<string, Dictionary<OsmEdge, int>?>? split,
            HashSet<OsmEdge>? reversed, Dictionary<OsmEdge, int>? oneWay)
        {
            var g = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (OsmEdge e in edges)
            {
                if (removed != null && removed(e)) continue;
                string a = NodeKey(e.From, split?.Invoke(e.From), e), b = NodeKey(e.To, split?.Invoke(e.To), e);
                int dir = e.OneWay;
                if (reversed != null && reversed.Contains(e)) dir = -dir;
                if (oneWay != null && oneWay.TryGetValue(e, out int d)) dir = d;
                if (dir >= 0) Add(g, a, b);
                if (dir <= 0) Add(g, b, a);
            }
            return g;
        }

        // For each anchor (by OSM id), the anchors reachable from its node in g.
        private static Dictionary<string, HashSet<string>> Reach(Dictionary<string, List<string>> g, Dictionary<string, string> anchorNode)
        {
            var atNode = anchorNode.GroupBy(kv => kv.Value).ToDictionary(gr => gr.Key, gr => gr.Select(kv => kv.Key).ToList(), StringComparer.Ordinal);
            var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var cache = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var kv in anchorNode)
            {
                if (!cache.TryGetValue(kv.Value, out var reached))
                {
                    reached = new HashSet<string>(StringComparer.Ordinal);
                    var seen = new HashSet<string>(StringComparer.Ordinal) { kv.Value };
                    var queue = new Queue<string>(); queue.Enqueue(kv.Value);
                    while (queue.Count > 0)
                    {
                        string n = queue.Dequeue();
                        if (atNode.TryGetValue(n, out var here)) reached.UnionWith(here);
                        if (g.TryGetValue(n, out var next)) foreach (string m in next) if (seen.Add(m)) queue.Enqueue(m);
                    }
                    reached.Remove(kv.Key);
                    cache[kv.Value] = reached;
                }
                var copy = new HashSet<string>(reached, StringComparer.Ordinal); copy.Remove(kv.Key);
                result[kv.Key] = copy;
            }
            return result;
        }

        // Nodes within limit metres along an undirected weighted graph (Dijkstra).
        private static Dictionary<string, double> Within(Dictionary<string, List<(string, double)>> adj, string start, double limit)
        {
            var dist = new Dictionary<string, double>(StringComparer.Ordinal) { [start] = 0 };
            var open = new SortedSet<(double, string)> { (0, start) };
            while (open.Count > 0)
            {
                var (d, n) = open.Min; open.Remove(open.Min);
                if (d > dist[n]) continue;
                if (!adj.TryGetValue(n, out var next)) continue;
                foreach (var (m, l) in next)
                {
                    double nd = d + l;
                    if (nd > limit || (dist.TryGetValue(m, out double old) && old <= nd)) continue;
                    dist[m] = nd; open.Add((nd, m));
                }
            }
            return dist;
        }

        // ---- geometry ----
        private static double D(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
        private static double Length(RoadPoint[] l) { double s = 0; for (int i = 1; i < l.Length; i++) s += D(l[i - 1], l[i]); return s; }

        internal static RoadPoint[] Densify(RoadPoint[] line, double step)
        {
            var result = new List<RoadPoint> { line[0] };
            for (int i = 1; i < line.Length; i++)
            {
                double d = D(line[i - 1], line[i]);
                int n = Math.Max(1, (int)Math.Ceiling(d / step));
                for (int k = 1; k <= n; k++) result.Add(new RoadPoint(line[i - 1].X + (line[i].X - line[i - 1].X) * k / n, line[i - 1].Z + (line[i].Z - line[i - 1].Z) * k / n));
            }
            return result.ToArray();
        }

        private static double Dist(RoadPoint p, RoadPoint[] line)
        {
            double best = double.MaxValue;
            for (int i = 1; i < line.Length; i++)
            {
                RoadPoint a = line[i - 1], b = line[i];
                double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
                double t = l2 <= 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
                best = Math.Min(best, D(p, new RoadPoint(a.X + dx * t, a.Z + dz * t)));
            }
            return best;
        }

        // Sign of the planned piece's direction along the OSM line where they are close.
        private static double Along(RoadPoint[] osm, RoadPoint[] piece)
        {
            double sum = 0;
            for (int i = 1; i < piece.Length; i++)
            {
                RoadPoint m = new RoadPoint((piece[i - 1].X + piece[i].X) / 2, (piece[i - 1].Z + piece[i].Z) / 2);
                int k = 1; double best = double.MaxValue;
                for (int j = 1; j < osm.Length; j++)
                {
                    double d = Dist(m, new[] { osm[j - 1], osm[j] });
                    if (d < best) { best = d; k = j; }
                }
                if (best > CoverMetres) continue;
                sum += (piece[i].X - piece[i - 1].X) * (osm[k].X - osm[k - 1].X) + (piece[i].Z - piece[i - 1].Z) * (osm[k].Z - osm[k - 1].Z);
            }
            return sum;
        }

        private static double Sample(double[] h, double t)
        {
            double x = t * (h.Length - 1); int i = Math.Min(h.Length - 2, (int)Math.Floor(x));
            return h[i] + (h[i + 1] - h[i]) * (x - i);
        }

        // First crossing of two polylines; t as the fraction of each line's sample index.
        private static bool Intersect(RoadPoint[] a, RoadPoint[] b, out RoadPoint at, out double ta, out double tb)
        {
            for (int i = 1; i < a.Length; i++)
                for (int j = 1; j < b.Length; j++)
                {
                    RoadPoint p = a[i - 1], r = new RoadPoint(a[i].X - p.X, a[i].Z - p.Z), q = b[j - 1], s = new RoadPoint(b[j].X - q.X, b[j].Z - q.Z);
                    double den = r.X * s.Z - r.Z * s.X;
                    if (Math.Abs(den) < 1e-9) continue;
                    double u = ((q.X - p.X) * s.Z - (q.Z - p.Z) * s.X) / den, v = ((q.X - p.X) * r.Z - (q.Z - p.Z) * r.X) / den;
                    if (u < 0 || u > 1 || v < 0 || v > 1) continue;
                    at = new RoadPoint(p.X + r.X * u, p.Z + r.Z * u);
                    ta = (i - 1 + u) / (a.Length - 1); tb = (j - 1 + v) / (b.Length - 1);
                    return true;
                }
            at = default; ta = tb = 0;
            return false;
        }

        private static ulong Hash(string s) { ulong h = 14695981039346656037UL; foreach (char c in s) { h ^= c; h *= 1099511628211UL; } return h; }

        private static void Add<TK, TV>(Dictionary<TK, List<TV>> d, TK k, TV v) where TK : notnull { if (!d.TryGetValue(k, out var l)) d.Add(k, l = new List<TV>()); l.Add(v); }
        private static void Add(Dictionary<string, HashSet<string>> d, string k, string v) { if (!d.TryGetValue(k, out var l)) d.Add(k, l = new HashSet<string>(StringComparer.Ordinal)); l.Add(v); }

        private sealed class Grid
        {
            private readonly double _cell;
            private readonly Dictionary<(long, long), List<int>> _ints = new Dictionary<(long, long), List<int>>();
            private readonly Dictionary<(long, long), List<string>> _ids = new Dictionary<(long, long), List<string>>();
            public Grid(double cell) { _cell = cell; }
            private (long, long) Key(RoadPoint p) => ((long)Math.Floor(p.X / _cell), (long)Math.Floor(p.Z / _cell));
            public void Add(RoadPoint p, int i) { var k = Key(p); if (!_ints.TryGetValue(k, out var l)) _ints.Add(k, l = new List<int>()); if (l.Count == 0 || l[l.Count - 1] != i) l.Add(i); }
            public void Add(RoadPoint p, string id) { var k = Key(p); if (!_ids.TryGetValue(k, out var l)) _ids.Add(k, l = new List<string>()); l.Add(id); }
            public IEnumerable<int> Near(RoadPoint p, double r) => Cells(p, r).SelectMany(k => _ints.TryGetValue(k, out var l) ? l : Enumerable.Empty<int>()).Distinct();
            public IEnumerable<string> NearIds(RoadPoint p, double r) => Cells(p, r).SelectMany(k => _ids.TryGetValue(k, out var l) ? l : Enumerable.Empty<string>()).Distinct();
            private IEnumerable<(long, long)> Cells(RoadPoint p, double r)
            {
                long x0 = (long)Math.Floor((p.X - r) / _cell), x1 = (long)Math.Floor((p.X + r) / _cell), z0 = (long)Math.Floor((p.Z - r) / _cell), z1 = (long)Math.Floor((p.Z + r) / _cell);
                for (long x = x0; x <= x1; x++) for (long z = z0; z <= z1; z++) yield return (x, z);
            }
        }

        /// <summary>A plain summary: counts by kind and cause, origin-destination ranking, and the first examples.</summary>
        public static string Summary(string place, Result r, int examples, RoadPoint? focus = null, double focusRadius = 0)
        {
            var sb = new StringBuilder();
            string I(long v) => v.ToString(CultureInfo.InvariantCulture);
            sb.AppendLine("== " + place + ": " + r.OsmEdges + " OSM edges, " + r.OsmJunctions + " OSM junctions, " + r.Anchors + " major-road junctions as origins/destinations");
            double pct(long v) => r.OdOsm == 0 ? 0 : 100.0 * v / r.OdOsm;
            sb.AppendLine("OD pairs reachable in OSM " + I(r.OdOsm) + "; kept in the plan " + I(r.OdPlanKept) + " (lost " + I(r.OdOsm - r.OdPlanKept) + ", " + pct(r.OdOsm - r.OdPlanKept).ToString("0.0", CultureInfo.InvariantCulture)
                + "%); plan-only pairs (spurious joins) " + I(r.OdPlanSpurious)
                + (r.OdLostByCause.Count == 0 ? string.Empty : "; of the lost, explained by all modelled damage " + I(r.OdLostAllDamage)));
            if (r.OdLostByCause.Count != 0)
            {
                sb.AppendLine("OD pairs the plan loses, by cause (that cause's damage alone on the OSM graph also loses them):");
                foreach (var kv in r.OdLostByCause.OrderByDescending(kv => kv.Value)) sb.AppendLine("  " + I(kv.Value).PadLeft(8) + "  " + kv.Key);
                sb.AppendLine("plan-only pairs by cause (that cause's unexpected joins alone added to the OSM graph also create them):");
                foreach (var kv in r.OdSpuriousByCause.OrderByDescending(kv => kv.Value)) sb.AppendLine("  " + I(kv.Value).PadLeft(8) + "  " + kv.Key);
                foreach (var j in r.SpuriousByJoin.Take(examples * 2)) sb.AppendLine("    one join alone " + I(j.Item1).PadLeft(6) + "  " + j.Item2);
            }
            sb.AppendLine("major-road junctions losing pairs in the plan: " + r.Stranded.Count + "; cut off from at least a quarter of the others: " + r.Stranded.Count(s => s.Item1 >= r.Anchors / 2));
            foreach (var s in r.Stranded.Take(examples * 3)) sb.AppendLine("  " + s.Item2);
            foreach (string kind in new[] { LostEdge, Replaced, Split, DeadEnd, Join, Collapse, GradeJoin, Reversed, LostDirection, Sink })
            {
                var list = r.Of(kind).ToList();
                sb.AppendLine(kind + ": " + list.Count);
                foreach (var g in list.GroupBy(i => i.Cause).OrderByDescending(g => g.Count()))
                {
                    sb.AppendLine("  " + I(g.Count()).PadLeft(6) + "  " + g.Key);
                    foreach (Incident i in g.Take(examples)) sb.AppendLine("          e.g. " + i.Text + " at " + i.At);
                }
            }
            // WORLDENGINE_LIST="unexpected join;grade crossing": every incident of those kinds.
            foreach (string kind in (Environment.GetEnvironmentVariable("WORLDENGINE_LIST") ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                foreach (Incident i in r.Of(kind).OrderBy(i => i.Cause, StringComparer.Ordinal))
                    sb.AppendLine("  list " + kind + " [" + i.Cause + "] " + i.Text + " at " + i.At);
            if (focus.HasValue)
            {
                sb.AppendLine("within " + focusRadius + " m of " + focus.Value + ":");
                foreach (Incident i in r.Incidents.Where(i => D(i.At, focus.Value) <= focusRadius).OrderBy(i => i.Kind))
                    sb.AppendLine("  " + i.Kind + " [" + i.Cause + "] " + i.Text + " at " + i.At);
            }
            return sb.ToString();
        }
    }
}
