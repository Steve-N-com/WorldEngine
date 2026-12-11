using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Import
{
    /// <summary>Chooses how to represent the source street graph before fitting individual game courses.</summary>
    internal static class SurfaceStreets
    {
        internal const string BlockPrefix = "street-block:";
        private const double ShortForkMetres = 65;
        private const double TunnelApproachMetres = 300;
        private const double BridgeApproachMetres = 65;

        internal static bool IsBlock(RoadSubmission road) => road.PieceId.StartsWith(BlockPrefix, StringComparison.Ordinal);
        internal static bool IsSurface(CarriagewayFacts facts) => !facts.Grade && !facts.Link && !facts.Highway;
        private static bool IsStreetApproach(CarriagewayFacts facts) => !facts.Grade && !facts.Link && facts.Class > RoadClass.Trunk;

        private static int ClassBand(RoadClass roadClass) => roadClass <= RoadClass.Secondary ? 0
            : roadClass <= RoadClass.LivingStreet ? 1 : (int)roadClass;

        internal static bool SameStreet(RoadSubmission a, RoadSubmission b, CarriagewayFacts aFacts, CarriagewayFacts bFacts) =>
            ClassBand(aFacts.Class) == ClassBand(bFacts.Class)
            && (a.Name.Equals(b.Name, StringComparison.OrdinalIgnoreCase)
                || aFacts.Reference.Length > 0 && aFacts.Reference.Equals(bFacts.Reference, StringComparison.OrdinalIgnoreCase));

        // Keep deck approaches and streets directly attached to a ramp in the existing
        // planner. A paired carriageway may have the same name but no direct contact with the ramp.
        internal static HashSet<string> GradeApproaches(CanonicalTransportGraph graph, Dictionary<long, string> ids,
            IReadOnlyDictionary<string, CarriagewayFacts> facts)
        {
            var edges = graph.Edges.Where(e => ids.ContainsKey(e.SourceWayId)).ToArray();
            var ramps = new HashSet<string>(edges.Where(e => facts[ids[e.SourceWayId]] is { Link: true, Class: <= RoadClass.Trunk })
                .SelectMany(e => new[] { e.FromNodeId, e.ToNodeId }), StringComparer.Ordinal);
            var slipEnds = new HashSet<string>(edges.Where(e => facts[ids[e.SourceWayId]] is { Link: true, Class: RoadClass.Primary })
                .SelectMany(e => new[] { e.FromNodeId, e.ToNodeId }), StringComparer.Ordinal);
            var bridges = new HashSet<string>(edges.Where(e => facts[ids[e.SourceWayId]] is { Grade: true, Level: >= 0, Class: < RoadClass.Service })
                .SelectMany(e => new[] { e.FromNodeId, e.ToNodeId }), StringComparer.Ordinal);
            var tunnels = new HashSet<string>(edges.Where(e => facts[ids[e.SourceWayId]] is { Grade: true, Level: < 0, Class: < RoadClass.Service })
                .SelectMany(e => new[] { e.FromNodeId, e.ToNodeId }), StringComparer.Ordinal);
            var corridors = new HashSet<(string, int)>(edges.Where(e => facts[ids[e.SourceWayId]].Grade
                    || (IsStreetApproach(facts[ids[e.SourceWayId]]) && (ramps.Contains(e.FromNodeId) || ramps.Contains(e.ToNodeId))))
                .Select(e => (StreetKey(e), ClassBand(facts[ids[e.SourceWayId]].Class))).Where(k => k.Item1.Length > 0));
            var sources = new HashSet<string>(edges.Where(e => IsStreetApproach(facts[ids[e.SourceWayId]])
                    && (slipEnds.Contains(e.FromNodeId) || slipEnds.Contains(e.ToNodeId)
                        || corridors.Contains((StreetKey(e), ClassBand(facts[ids[e.SourceWayId]].Class)))))
                .Select(e => ids[e.SourceWayId]), StringComparer.Ordinal);
            // The grade planner can extend a bridge or tunnel beyond its tagged way through
            // several short ground approaches. Keep the connected approaches as mapped input.
            var touching = edges.SelectMany(e => new[] { (e.FromNodeId, e), (e.ToNodeId, e) }).ToLookup(x => x.Item1, x => x.e, StringComparer.Ordinal);
            var distance = bridges.Concat(ramps).Concat(tunnels).Distinct(StringComparer.Ordinal)
                .ToDictionary(n => n, n => tunnels.Contains(n) ? 0d : TunnelApproachMetres - BridgeApproachMetres, StringComparer.Ordinal);
            var pending = new SortedSet<(double Length, string Node)>(Comparer<(double Length, string Node)>.Create((a, b) =>
                a.Length != b.Length ? a.Length.CompareTo(b.Length) : StringComparer.Ordinal.Compare(a.Node, b.Node)));
            foreach (var seed in distance) pending.Add((seed.Value, seed.Key));
            while (pending.Count > 0)
            {
                var next = pending.Min;
                pending.Remove(next);
                var at = graph.GetNode(next.Node).Coordinate;
                foreach (TransportGraphEdge edge in touching[next.Node])
                {
                    string source = ids[edge.SourceWayId];
                    if (!IsStreetApproach(facts[source])) continue;
                    sources.Add(source);
                    string far = edge.FromNodeId == next.Node ? edge.ToNodeId : edge.FromNodeId;
                    var end = graph.GetNode(far).Coordinate;
                    double walked = next.Length + StreetScores.Distance(new RoadPoint(at.X, at.Z), new RoadPoint(end.X, end.Z));
                    if (walked >= TunnelApproachMetres || (distance.TryGetValue(far, out double old) && old <= walked)) continue;
                    if (distance.ContainsKey(far)) pending.Remove((old, far));
                    distance[far] = walked;
                    pending.Add((walked, far));
                }
            }
            return sources;

            string StreetKey(TransportGraphEdge e) => e.Reference.Length > 0 ? e.Reference : e.PrimaryName;
        }

        internal static (List<(RoadSubmission Road, RoadTypeChoice Choice)> Pieces, int Merged, int Left,
            IReadOnlyDictionary<string, RoadPoint[]> Origins, HashSet<string> KeepCarriageways) Plan(
            List<(RoadSubmission Road, RoadTypeChoice Choice)> edges, Dictionary<RoadSubmission, RoadPoint[]> lines,
            IReadOnlyDictionary<string, CarriagewayFacts> facts, IReadOnlyDictionary<string, TransportWaySemantics> semantics,
            IReadOnlyDictionary<string, int?> laneFillStreets, RoadCatalogue catalogue, List<ReportEntry> report,
            Func<string, bool> legacySource, Func<RoadSubmission, RoadType, bool, IEnumerable<RoadSubmission>> fitMapped,
            HashSet<string> restrictedJunctions, HashSet<string> viaWays)
        {
            var mapped = new HashSet<RoadSubmission>(lines.Keys);
            var notes = new Dictionary<string, string>(StringComparer.Ordinal);
            edges = FoldForks(edges, lines, facts, catalogue, notes);
            var folded = new HashSet<string>(lines.Keys.Where(p => !mapped.Contains(p)).Select(p => p.PieceId), StringComparer.Ordinal);
            var linesById = edges.Where(p => lines.ContainsKey(p.Road)).ToDictionary(p => p.Road.PieceId, p => lines[p.Road], StringComparer.Ordinal);
            var surfaceLines = lines.Where(p => !legacySource(p.Key.SourceId)).ToDictionary(p => p.Key, p => p.Value);
            DividedRoads.Result divided = DividedRoads.Merge(edges, facts, catalogue, report, surfaceLines,
                restrictedJunctions: restrictedJunctions, viaWays: viaWays);
            var work = divided.Pieces.Where(p => linesById.ContainsKey(p.Road.PieceId)).Select(p => new Edge(p.Road, p.Choice, linesById[p.Road.PieceId])).ToArray();
            var touching = divided.Pieces.SelectMany(p => new[] { (Node: p.Road.StartEndpoint, p.Road), (Node: p.Road.EndEndpoint, p.Road) })
                .ToLookup(p => p.Node, p => p.Road, StringComparer.Ordinal);
            var byRoad = work.ToDictionary(e => e.Road);
            var done = new HashSet<Edge>();
            var pieces = new List<(RoadSubmission, RoadTypeChoice)>(divided.Pieces.Count);
            foreach (var pair in divided.Pieces)
            {
                if (!byRoad.TryGetValue(pair.Road, out Edge first))
                {
                    pieces.Add(pair);
                    continue;
                }
                if (!done.Add(first)) continue;
                var block = new LinkedList<(Edge Edge, bool Reverse)>();
                block.AddLast((first, false));
                if (MayGroup(first))
                {
                    Extend(atStart: false);
                    Extend(atStart: true);
                }
                var line = new List<RoadPoint>();
                foreach (var item in block)
                    line.AddRange((item.Reverse ? item.Edge.Line.Reverse() : item.Edge.Line).Skip(line.Count == 0 ? 0 : 1));
                bool grouped = block.Count > 1;
                bool locked = grouped || folded.Contains(first.Road.PieceId);
                IEnumerable<(Edge Edge, bool Reverse)> candidates = block;
                if (grouped && block.Any(e => laneFillStreets.TryGetValue(e.Edge.Road.SourceId, out int? lanes) && lanes.HasValue))
                {
                    // Choose one type for the block, letting its own mapped lanes take precedence.
                    var mappedLanes = block.Where(e => semantics[e.Edge.Road.SourceId] is
                        { Lanes: not null } or { LanesForward: not null } or { LanesBackward: not null }).ToArray();
                    if (mappedLanes.Length > 0) candidates = mappedLanes;
                }
                // Keep the block at street width if part of it needs a street.
                if (catalogue.RoadBuilderTypes.Count != 0 && candidates.Any(e => !e.Edge.Choice.Best.IsRoadBuilderAlley))
                    candidates = candidates.Where(e => !e.Edge.Choice.Best.IsRoadBuilderAlley);
                var lead = candidates.GroupBy(e => e.Edge.Choice.Best.PrefabId, StringComparer.Ordinal)
                    .OrderByDescending(g => g.Sum(e => e.Edge.Length)).ThenBy(g => g.Key, StringComparer.Ordinal)
                    .First().OrderByDescending(e => e.Edge.Length).First();
                Edge leading = lead.Edge;
                RoadTypeChoice choice = leading.Choice;
                RoadType? asymmetric = AsymmetricType(lead, block);
                bool reverseType = asymmetric != null && asymmetric.ForwardLanes != semantics[leading.Road.SourceId].LanesForward;
                if (asymmetric != null) choice = new RoadTypeChoice(asymmetric, Array.Empty<RoadType>());
                var start = block.First.Value;
                var end = block.Last.Value;
                if (!grouped && mapped.Contains(first.Road))
                {
                    pieces.AddRange(fitMapped(first.Road, choice.Best, reverseType).Select(s => (s, choice)));
                    continue;
                }
                string from = start.Reverse ? start.Edge.Road.EndEndpoint : start.Edge.Road.StartEndpoint;
                string to = end.Reverse ? end.Edge.Road.StartEndpoint : end.Edge.Road.EndEndpoint;
                bool reverseBlock = asymmetric != null ? lead.Reverse != reverseType
                    : lead.Reverse && choice.Best.IsRoadBuilder && choice.Best.HasAsymmetricLayout;
                if (reverseBlock)
                {
                    line.Reverse();
                    (from, to) = (to, from);
                }
                string id = locked ? BlockPrefix + first.Road.PieceId : first.Road.PieceId;
                var curves = Fit(line, choice.Best, from == to);
                if (grouped && curves.Any(c => RoadCurveFit.Length(c) < RoadsCleanup.ConnectedMinimumMeters(choice.Best)))
                {
                    // A shorter minimum may fit the entire block, so choose it here while the type is still a block decision.
                    foreach (RoadType type in choice.NarrowerAlternatives)
                    {
                        var narrower = Fit(line, type, from == to);
                        if (narrower.Any(c => RoadCurveFit.Length(c) < RoadsCleanup.ConnectedMinimumMeters(type))) continue;
                        choice = new RoadTypeChoice(type, Array.Empty<RoadType>());
                        curves = narrower;
                        break;
                    }
                    if (curves.Any(c => RoadCurveFit.Length(c) < RoadsCleanup.ConnectedMinimumMeters(choice.Best))
                        && block.All(e => mapped.Contains(e.Edge.Road)))
                    {
                        foreach (var item in block)
                            pieces.AddRange(fitMapped(item.Edge.Road, item.Edge.Choice.Best, false).Select(s => (s, item.Edge.Choice)));
                        continue;
                    }
                }
                if (locked) choice = new RoadTypeChoice(choice.Best, Array.Empty<RoadType>(), choice.VanillaFallback);
                for (int i = 0; i < curves.Count; i++)
                {
                    RoadCurveFit.Cubic curve = curves[i];
                    string a = i == 0 ? from : Joint(i);
                    string b = i == curves.Count - 1 ? to : Joint(i + 1);
                    pieces.Add((new RoadSubmission(leading.Road.Feature, leading.Road.SourceId, id, choice.Best.PrefabId,
                        a, b, curve.A, curve.B, curve.C, curve.D, leading.Road.Name), choice));
                }
                if (grouped && curves.Count > 0)
                    foreach (var item in block)
                    {
                        Edge edge = item.Edge;
                        Note(edge.Road.Feature, "its pieces were simplified into one street block"
                            + (edge.Road.Feature == leading.Road.Feature ? string.Empty : " with road " + leading.Road.SourceId)
                            + " using " + choice.Best.PrefabId);
                        if (asymmetric != null)
                        {
                            bool reversed = item.Reverse != reverseBlock;
                            int forward = (reversed ? asymmetric.BackwardLanes : asymmetric.ForwardLanes)!.Value;
                            int backward = (reversed ? asymmetric.ForwardLanes : asymmetric.BackwardLanes)!.Value;
                            TransportWaySemantics tags = semantics[edge.Road.SourceId];
                            if (tags.LanesForward < forward || tags.LanesBackward < backward || tags.Lanes < forward + backward)
                            {
                                string note = FormattableString.Invariant($"an asymmetric block uses {choice.Best.PrefabId}, which gives this way {forward} forward and {backward} backward lanes");
                                string prior = notes[edge.Road.Feature];
                                if (!prior.Contains(note)) notes[edge.Road.Feature] = prior + "; " + note;
                            }
                        }
                    }

                string Joint(int i) => id + ":joint:" + i.ToString(CultureInfo.InvariantCulture);

                void Extend(bool atStart)
                {
                    while (true)
                    {
                        var current = atStart ? block.First.Value : block.Last.Value;
                        bool fromStart = atStart != current.Reverse;
                        string node = fromStart ? current.Edge.Road.StartEndpoint : current.Edge.Road.EndEndpoint;
                        if (restrictedJunctions.Contains(node)) return;
                        RoadSubmission[] arms = touching[node].Take(3).ToArray();
                        if (arms.Length != 2) return;
                        RoadSubmission partner = arms[0] == current.Edge.Road ? arms[1] : arms[0];
                        if (!byRoad.TryGetValue(partner, out Edge next) || done.Contains(next) || !MayGroup(next)
                            || !Continues(current.Edge, next, node, facts)
                            || CrossesLaneFillBoundary(current.Edge.Road.SourceId, next.Road.SourceId)) return;
                        bool reverse = atStart == (partner.StartEndpoint == node);
                        if (reverse && next.Choice.Best.OneWay) return;
                        done.Add(next);
                        if (atStart) block.AddFirst((next, reverse)); else block.AddLast((next, reverse));
                    }
                }
            }
            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry old = report[i];
                if (old.Outcome == Outcome.Skipped || !notes.TryGetValue(old.Feature, out string reason)) continue;
                report[i] = new ReportEntry(Outcome.Approximated, old.Feature, old.Reason.Length > 0 ? old.Reason + "; " + reason : reason, old.Count);
            }
            return (pieces, divided.Merged, divided.Left, divided.JunctionOrigins!, divided.KeepCarriageways!);

            RoadType? AsymmetricType((Edge Edge, bool Reverse) lead, IEnumerable<(Edge Edge, bool Reverse)> block)
            {
                Edge leading = lead.Edge;
                TransportWaySemantics tags = semantics[leading.Road.SourceId];
                if (leading.Choice.Best.OneWay || tags.IsRoundabout || tags.LanesForward is not int forward
                    || tags.LanesBackward is not int backward || forward == backward
                    || tags.Lanes.HasValue && tags.Lanes != (long)forward + backward
                    || leading.Choice.Best.ForwardLanes == forward && leading.Choice.Best.BackwardLanes == backward)
                    return null;

                foreach (var item in block)
                {
                    TransportWaySemantics member = semantics[item.Edge.Road.SourceId];
                    if (folded.Contains(item.Edge.Road.PieceId)) return null;
                    bool reversed = item.Reverse != lead.Reverse;
                    if (!FitsMappedLanes(member, reversed ? backward : forward, reversed ? forward : backward))
                        return null;
                }

                return catalogue.FindAsymmetricStreet(facts[leading.Road.SourceId].Class, forward, backward, RoadsLayer.HasCycleLane(tags));
            }

            bool CrossesLaneFillBoundary(string a, string b)
            {
                if (!laneFillStreets.ContainsKey(a) && !laneFillStreets.ContainsKey(b)) return false;
                return semantics[a].Highway != semantics[b].Highway
                    || !string.Equals(semantics[a].Name.Trim(), semantics[b].Name.Trim(), StringComparison.OrdinalIgnoreCase);
            }

            bool MayGroup(Edge edge) => edge.Road.Name.Length > 0
                && !viaWays.Contains(edge.Road.SourceId)
                && (!legacySource(edge.Road.SourceId) || notes.ContainsKey(edge.Road.Feature));

            void Note(string feature, string reason)
            {
                if (!notes.ContainsKey(feature)) notes.Add(feature, reason);
            }
        }

        private static bool FitsMappedLanes(TransportWaySemantics tags, int forward, int backward)
        {
            if (tags.LanesBothWays > 0 || tags.LanesForward > forward || tags.LanesBackward > backward)
                return false;
            if (tags.Lanes is not int total) return true;
            if (total > (long)forward + backward) return false;

            // When just one direction is tagged, the total still sets a minimum for the other.
            if (tags.LanesForward is int f) return tags.LanesBackward.HasValue || total - f <= backward;
            if (tags.LanesBackward is int b) return total - b <= forward;
            if (tags.LanesBothWays == null && total % 2 != 0) return false;
            return (total + 1L) / 2 <= Math.Min(forward, backward);
        }

        private static List<RoadCurveFit.Cubic> Fit(List<RoadPoint> line, RoadType type, bool loop)
        {
            var curves = RoadCurveFit.Fit(line, type.WidthMeters / 2);
            if (loop && curves.Count == 1)
            {
                var c = curves[0];
                return new RoadsLayer.Curve("loop", "loop", c.A, c.B, c.C, c.D).Halves("middle")
                    .Select(h => new RoadCurveFit.Cubic(h.A, h.B, h.C, h.D)).ToList();
            }
            return curves;
        }

        private sealed class Edge
        {
            public Edge(RoadSubmission road, RoadTypeChoice choice, RoadPoint[] raw)
            {
                Road = road;
                Choice = choice;
                Line = (RoadPoint[])raw.Clone();
                Line[0] = road.Start;
                Line[Line.Length - 1] = road.End;
                for (int i = 1; i < Line.Length; i++) Length += StreetScores.Distance(Line[i - 1], Line[i]);
            }

            public RoadSubmission Road { get; }
            public RoadTypeChoice Choice { get; }
            public RoadPoint[] Line { get; }
            public double Length { get; }
        }

        private static bool Continues(Edge a, Edge b, string node, IReadOnlyDictionary<string, CarriagewayFacts> facts)
        {
            if (a.Choice.Best.OneWay != b.Choice.Best.OneWay || facts[a.Road.SourceId].Link || facts[b.Road.SourceId].Link
                || !SameStreet(a.Road, b.Road, facts[a.Road.SourceId], facts[b.Road.SourceId])) return false;
            if (a.Road.Name.Length > 0 || b.Road.Name.Length > 0)
                return true;
            if (a.Road.SourceId == b.Road.SourceId) return true;
            return Cosine(Away(a.Road, node), Away(b.Road, node)) < -0.94;
        }

        // Two opposing turn channels on the same approach may attach to different points on the
        // same through street. Keep the nearer-to-square arm as one two-way junction.
        private static List<(RoadSubmission Road, RoadTypeChoice Choice)> FoldForks(
            List<(RoadSubmission Road, RoadTypeChoice Choice)> edges, Dictionary<RoadSubmission, RoadPoint[]> lines,
            IReadOnlyDictionary<string, CarriagewayFacts> facts, RoadCatalogue catalogue, Dictionary<string, string> notes)
        {
            var at = edges.SelectMany(e => new[] { (Id: e.Road.StartEndpoint, e.Road, e.Choice), (Id: e.Road.EndEndpoint, e.Road, e.Choice) })
                .ToLookup(x => x.Id, x => (x.Road, x.Choice), StringComparer.Ordinal);
            var removed = new HashSet<RoadSubmission>();
            var replacements = new Dictionary<RoadSubmission, (RoadSubmission, RoadTypeChoice)>();
            foreach (var node in at.Where(g => g.Count() == 3))
            {
                var arms = node.ToArray();
                var forks = arms.Where(x => x.Choice.Best.OneWay && lines.ContainsKey(x.Road)).ToArray();
                if (forks.Length != 2 || forks.Any(f => removed.Contains(f.Road) || replacements.ContainsKey(f.Road))) continue;
                var stem = arms.SingleOrDefault(x => !x.Choice.Best.OneWay);
                if (stem.Road == null) continue;
                RoadSubmission a = forks[0].Road, b = forks[1].Road, through = stem.Road;
                if (!lines.ContainsKey(through) || through.Name.Length == 0 || a.Name != through.Name || b.Name != through.Name
                    || (a.StartEndpoint == node.Key) == (b.StartEndpoint == node.Key)
                    || new Edge(a, forks[0].Choice, lines[a]).Length > ShortForkMetres
                    || new Edge(b, forks[1].Choice, lines[b]).Length > ShortForkMetres) continue;
                string aTip = Other(a, node.Key), bTip = Other(b, node.Key);
                var carrier = at[aTip].Where(x => x.Road != a && !x.Choice.Best.OneWay && lines.ContainsKey(x.Road)
                    && x.Road.Name.Length > 0 && x.Road.Name != through.Name && Other(x.Road, aTip) == bTip).ToArray();
                if (carrier.Length != 1 || at[aTip].Count() != 3 || at[bTip].Count() != 3
                    || !at[aTip].Any(x => x.Road != a && x.Road != carrier[0].Road && !x.Choice.Best.OneWay && x.Road.Name == carrier[0].Road.Name)
                    || !at[bTip].Any(x => x.Road != b && x.Road != carrier[0].Road && !x.Choice.Best.OneWay && x.Road.Name == carrier[0].Road.Name)) continue;
                RoadSubmission cross = carrier[0].Road;
                double departureA = Math.Abs(Cosine(Away(a, aTip), Away(cross, aTip)));
                double departureB = Math.Abs(Cosine(Away(b, bTip), Away(cross, bTip)));
                RoadSubmission keep = departureA <= departureB ? a : b, drop = keep == a ? b : a;
                CarriagewayFacts fact = facts[through.SourceId];
                RoadTypeChoice? choice = catalogue.Find(fact.Class, RoadDirection.TwoWay, fact.Lanes);
                if (choice == null) continue;
                var junction = new RoadSubmission(keep.Feature, keep.SourceId, keep.PieceId, choice.Best.PrefabId, keep.StartEndpoint, keep.EndEndpoint,
                    keep.Start, keep.Control1, keep.Control2, keep.End, keep.Name);
                replacements[keep] = (junction, choice);
                RoadPoint[] course = lines[keep];
                if (course.All(p => DistanceToChord(p, keep.Start, keep.End) <= StreetScores.MaximumEndMove))
                    course = new[] { keep.Start, keep.End };
                lines[junction] = course;
                removed.Add(drop);
                notes[keep.Feature] = "the approach's two one-way turn channels were simplified to one two-way connection";
                notes[drop.Feature] = "its turn channel was simplified into the approach's two-way connection";
            }
            return edges.Where(p => !removed.Contains(p.Road)).Select(p => replacements.TryGetValue(p.Road, out var replacement) ? replacement : p).ToList();
        }

        private static string Other(RoadSubmission road, string node) => road.StartEndpoint == node ? road.EndEndpoint : road.StartEndpoint;

        private static RoadPoint Away(RoadSubmission road, string node) => road.StartEndpoint == node
            ? new RoadPoint(road.End.X - road.Start.X, road.End.Z - road.Start.Z)
            : new RoadPoint(road.Start.X - road.End.X, road.Start.Z - road.End.Z);

        private static double Cosine(RoadPoint a, RoadPoint b) =>
            (a.X * b.X + a.Z * b.Z) / Math.Sqrt((a.X * a.X + a.Z * a.Z) * (b.X * b.X + b.Z * b.Z));

        private static double DistanceToChord(RoadPoint p, RoadPoint a, RoadPoint b)
        {
            double x = b.X - a.X, z = b.Z - a.Z;
            double t = Math.Max(0, Math.Min(1, ((p.X - a.X) * x + (p.Z - a.Z) * z) / (x * x + z * z)));
            return StreetScores.Distance(p, new RoadPoint(a.X + t * x, a.Z + t * z));
        }

        // A narrower counterpart can resolve an overlap without moving an end or
        // changing the block's direction or lane capacity.
        internal static int NarrowStreetTypes(RoadsPlan plan, RoadCatalogue catalogue, List<ReportEntry> report, Func<string, bool> preserve)
        {
            var types = catalogue.Types.ToDictionary(t => t.PrefabId, StringComparer.Ordinal);
            double Width(RoadSubmission road) => types.TryGetValue(road.PrefabId, out RoadType? type) ? type.WidthMeters : 8;
            var overlaps = StreetScores.ParallelOverlaps(plan.Submissions.Where(s => s.Level == 0).ToArray(), Width);
            var gradeEnds = new HashSet<string>(plan.Submissions.Where(s => s.Level != 0 || preserve(s.SourceId))
                .SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }), StringComparer.Ordinal);
            var clearances = new HashSet<RoadSubmission>(plan.ClearanceConflicts.SelectMany(c => new[] { c.Upper, c.Lower }));
            var borders = new HashSet<string>(plan.MapEdgeEnds.Select(e => e.Endpoint), StringComparer.Ordinal);
            var byBlock = plan.Submissions.ToLookup(s => s.PieceId, StringComparer.Ordinal);
            var at = plan.Submissions.Where(s => s.Level == 0)
                .SelectMany(s => new[] { (End: s.StartEndpoint, Road: s), (End: s.EndEndpoint, Road: s) })
                .ToLookup(s => s.End, s => s.Road, StringComparer.Ordinal);
            var narrower = new Dictionary<string, RoadType?>(StringComparer.Ordinal);
            var notes = new Dictionary<string, string>(StringComparer.Ordinal);
            var edited = new HashSet<RoadSubmission>();
            foreach (var (a, b) in overlaps)
            {
                RoadType? smallA = Narrower(a), smallB = Narrower(b);
                const string reason = "to clear a parallel road";
                if (smallA != null && !StreetScores.StillOverlaps(a, b, smallA.WidthMeters, Width(b))) Use(a, smallA, reason);
                else if (smallB != null && !StreetScores.StillOverlaps(a, b, Width(a), smallB.WidthMeters)) Use(b, smallB, reason);
                else if (smallA != null && smallB != null && !StreetScores.StillOverlaps(a, b, smallA.WidthMeters, smallB.WidthMeters))
                { Use(a, smallA, reason); Use(b, smallB, reason); }
            }
            // At a plain join, use the same type on both pieces when the narrower existing
            // type carries the same lanes and introduces no type change at the other end.
            foreach (var join in at)
            {
                var arms = join.Take(3).ToArray();
                if (arms.Length != 2 || arms[0].Name.Length == 0 || arms[0].PrefabId == arms[1].PrefabId
                    || !arms[0].Name.Equals(arms[1].Name, StringComparison.OrdinalIgnoreCase)) continue;
                var (wide, narrow) = Width(arms[0]) > Width(arms[1]) ? (arms[0], arms[1]) : (arms[1], arms[0]);
                RoadType? match = Narrower(wide);
                if (match?.PrefabId == narrow.PrefabId) Use(wide, match, "to keep the same type along the block");
            }

            for (int i = 0; i < report.Count; i++)
            {
                ReportEntry e = report[i];
                if (e.Outcome == Outcome.Skipped || !notes.TryGetValue(e.Feature, out string why)) continue;
                report[i] = new ReportEntry(e.Outcome == Outcome.Built ? Outcome.Approximated : e.Outcome, e.Feature,
                    e.Reason.Length > 0 ? e.Reason + "; " + why : why, e.Count);
            }
            return overlaps.Count(p => (!edited.Contains(p.A) && !edited.Contains(p.B))
                || StreetScores.StillOverlaps(p.A, p.B, Width(p.A), Width(p.B)));

            RoadType? Narrower(RoadSubmission road)
            {
                if (narrower.TryGetValue(road.PieceId, out RoadType? prior)) return prior;
                RoadType? choice = null;
                if (types.TryGetValue(road.PrefabId, out RoadType? current) && !current.IsRoadBuilder && current.ForwardLanes.HasValue && current.BackwardLanes.HasValue
                    && byBlock[road.PieceId].All(s => s.Level == 0 && s.PrefabId == road.PrefabId && !IsBlock(s) && !preserve(s.SourceId)
                        && !borders.Contains(s.StartEndpoint) && !borders.Contains(s.EndEndpoint)
                        && !gradeEnds.Contains(s.StartEndpoint) && !gradeEnds.Contains(s.EndEndpoint) && !clearances.Contains(s)
                        && !IntroducesTypeChange(s, s.StartEndpoint) && !IntroducesTypeChange(s, s.EndEndpoint)))
                {
                    choice = catalogue.VanillaTypes.Where(t => t.WidthMeters < current.WidthMeters && t.BuildsOnGround && !t.Highway && !t.UpgradeOnly
                        && RoadTypeFamilies.Of(t) is RoadTypeFamily.Street or RoadTypeFamily.Alley
                        && t.OneWay == current.OneWay && t.ForwardLanes == current.ForwardLanes && t.BackwardLanes == current.BackwardLanes
                        && t.BusLanes == current.BusLanes && t.TramLanes == current.TramLanes && t.BikeLanes == current.BikeLanes
                        && t.ParkingLanes == current.ParkingLanes && t.TramTracks == current.TramTracks && t.Upgrades == current.Upgrades
                        && Equals(t.GroundHeight, current.GroundHeight) && t.MaxSlope == current.MaxSlope
                        && (t.NodeOffsetMeters ?? 0) <= (current.NodeOffsetMeters ?? 0)
                        && RoadsCleanup.ConnectedMinimumMeters(t) <= RoadsCleanup.ConnectedMinimumMeters(current))
                        .OrderBy(t => t.WidthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal).FirstOrDefault();
                }
                narrower[road.PieceId] = choice;
                return choice;
            }

            bool IntroducesTypeChange(RoadSubmission road, string end) => road.Name.Length > 0
                && at[end].Any(s => s.PieceId != road.PieceId)
                && at[end].All(s => s.PrefabId == road.PrefabId && s.Name.Equals(road.Name, StringComparison.OrdinalIgnoreCase));

            void Use(RoadSubmission road, RoadType type, string reason)
            {
                foreach (RoadSubmission s in byBlock[road.PieceId])
                {
                    s.PrefabId = type.PrefabId;
                    foreach (RoadSubmission retry in s.RetryParts) retry.PrefabId = type.PrefabId;
                    edited.Add(s);
                    notes[s.Feature] = "the street block uses the narrower " + type.PrefabId + " with the same lanes " + reason;
                }
                narrower[road.PieceId] = null;
            }
        }
    }
}
