using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport.Topology;

namespace WorldEngine.Core.Realism
{
    public enum RoadRealismClass { MotorwayTrunk, PrimarySecondary, Local, Paths }
    public enum RoadRealismBucket { Matched, ExcusedGameLimit, Deferred, SourceGap, Failed }

    public sealed class RoadClassScore
    {
        private readonly double[] _metres = new double[5];
        public double Metres(RoadRealismBucket bucket) => _metres[(int)bucket];
        public double TruthMetres => _metres.Sum();
        public double? Recall => Fraction(Metres(RoadRealismBucket.Matched), ScorableMetres);
        internal double ScorableMetres => Metres(RoadRealismBucket.Matched) + Metres(RoadRealismBucket.Failed);
        public double? ExcusedShare => Fraction(Metres(RoadRealismBucket.ExcusedGameLimit), TruthMetres);
        public double PlannedMetres { get; internal set; }
        public double? Precision { get; internal set; }
        public double? MedianOffsetMetres { get; internal set; }
        public double? P95OffsetMetres { get; internal set; }

        internal void Add(RoadRealismBucket bucket, double metres) => _metres[(int)bucket] += metres;
        internal static double? Fraction(double part, double total) => total > 0 ? part / total : (double?)null;
    }

    /// <summary>Length-weighted plan fidelity to the recorded OpenStreetMap centre lines at Scale 1:1.</summary>
    public sealed class RoadRealismScore
    {
        private const double ShortRoadMetres = 16d;
        private const double SampleMetres = 2d;

        private RoadRealismScore(string truthHash, Drivability.Result drivability, HashSet<string> unscoredRoads,
            Dictionary<RoadRealismClass, RoadClassScore> classes,
            List<(RoadRealismClass Class, string SourceId, string EdgeId, double Metres)> shortRoads,
            Dictionary<(RoadRealismClass Class, RoadRealismBucket Bucket, string Decision, string Reason), double> explanations)
        {
            TruthHash = truthHash;
            DrivabilityLostEdges = drivability.Count(Drivability.LostEdge);
            LostEdges = drivability.Of(Drivability.LostEdge).Count(edge => !unscoredRoads.Contains(edge.Key));
            UnexpectedJoins = drivability.Count(Drivability.Join);
            LostHighwayRoutes = drivability.HighwayOdLost;
            Classes = classes;
            ShortRoads = shortRoads;
            Explanations = explanations;
            double scorable = classes.Values.Sum(c => c.ScorableMetres);
            double matched = classes.Values.Sum(c => c.Metres(RoadRealismBucket.Matched));
            double planned = classes.Values.Sum(c => c.PlannedMetres);
            double precise = classes.Values.Sum(c => (c.Precision ?? 0) * c.PlannedMetres);
            double recall = matched / scorable;
            double precision = planned > 0 ? precise / planned : 0;
            double geometry = recall + precision > 0 ? 2 * recall * precision / (recall + precision) : 0;
            TopologyFactor = Kept(LostEdges, drivability.OsmEdges - unscoredRoads.Count)
                * Kept(UnexpectedJoins, drivability.OsmJunctions)
                * Kept(LostHighwayRoutes, drivability.HighwayOdOsm);
            Score = scorable > 0 ? 100 * geometry * TopologyFactor : (double?)null;

            static double Kept(long losses, long total) => losses == 0 ? 1 : Math.Max(0, 1 - losses / (double)Math.Max(1, total));
        }

        public string TruthHash { get; }
        public double? Score { get; }
        public double TopologyFactor { get; }
        public IReadOnlyDictionary<RoadRealismClass, RoadClassScore> Classes { get; }
        public int LostEdges { get; }
        public int DrivabilityLostEdges { get; }
        public int UnexpectedJoins { get; }
        public long LostHighwayRoutes { get; }
        public IReadOnlyList<(RoadRealismClass Class, string SourceId, string EdgeId, double Metres)> ShortRoads { get; }
        public IReadOnlyDictionary<(RoadRealismClass Class, RoadRealismBucket Bucket, string Decision, string Reason), double> Explanations { get; }

        public static RoadRealismScore Measure(ImportResult result, ImportRequest request)
        {
            RoadsPlan? roads = result.Plan.Roads;
            if (roads?.Source != RoadSource.OpenStreetMap || roads.SourceDataset == null || roads.SourceGraph == null || roads.SourceContext == null)
                throw UnavailableTruth(result, Layer.Roads);
            if (request.Scale != 1d || roads.SourceContext.HorizontalScale != 1d)
                throw new ArgumentException("Road realism is measured at Scale 1:1.", nameof(request));

            RoadCatalogue catalogue = request.RoadCatalogue ?? throw new ArgumentException("A road catalogue is required.", nameof(request));
            // The plan's graph may have had mapped roundabouts replaced by synthetic junctions.
            RoadSelection selected = RoadSelection.Select(roads.SourceDataset, request.DetailLevel, request.RoadClasses);
            CanonicalTransportGraph mapped = new TransportTopologyCompiler().Compile(
                RoadsLayer.AtGroundLevel(roads.SourceDataset, selected.Included, out _), roads.SourceContext);
            Drivability.Net roadTruth = Drivability.FromSource(roads.Source, roads.SourceLevels, mapped, roads.SourceContext, mapped.Edges);
            Drivability.Net roadNet = Drivability.FromPlan(roads, result, catalogue);
            Drivability.Net? pathNet = null;
            Drivability.Net? pathTruth = null;
            if (request.Includes(Layer.Paths))
            {
                var (graph, edges) = PathsLayer.CompileMappedPaths(roads.SourceDataset, selected.Included, request, roads.SourceContext);
                pathTruth = Drivability.FromSource(roads.Source, null, graph, roads.SourceContext, edges);
                PathsPlan? paths = result.Plan.Paths;
                pathNet = paths?.Network.Source == RoadSource.OpenStreetMap && paths.SourceTruth.HasValue
                    ? Drivability.FromPaths(paths, result, catalogue)
                    : new Drivability.Net { HalfSize = pathTruth.HalfSize };
            }

            var widths = catalogue.Types.Select(t => (t.PrefabId, t.WidthMeters))
                .Concat(catalogue.Paths.Select(t => (t.PrefabId, t.WidthMeters)))
                .GroupBy(t => t.PrefabId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().WidthMeters, StringComparer.Ordinal);
            IReadOnlyDictionary<string, string> highways = roads.SourceHighways();
            RoadRealismClass PlannedClass(Drivability.Piece p) =>
                highways.TryGetValue(p.SourceId, out string highway) ? ClassOf(highway) : RoadRealismClass.Local;

            var roadEdgesById = roadNet.OsmEdges.ToDictionary(e => e.Id, StringComparer.Ordinal);
            var pathEdgesById = pathNet?.OsmEdges.ToDictionary(e => e.Id, StringComparer.Ordinal);
            var classes = new Dictionary<RoadRealismClass, RoadClassScore>();
            var shortRoads = new List<(RoadRealismClass, string, string, double)>();
            var explanations = new Dictionary<(RoadRealismClass, RoadRealismBucket, string, string), double>();
            foreach (RoadRealismClass @class in Enum.GetValues(typeof(RoadRealismClass)))
            {
                var metrics = new RoadClassScore();
                classes.Add(@class, metrics);
                bool paths = @class == RoadRealismClass.Paths;
                Drivability.Net? net = paths ? pathNet : roadNet;
                Drivability.Net? mappedNet = paths ? pathTruth : roadTruth;
                var plannedEdgesById = paths ? pathEdgesById : roadEdgesById;
                if (net == null || mappedNet == null || plannedEdgesById == null) continue;

                double inner = net.HalfSize - Drivability.Net.EdgeBandMetres;
                if (inner <= 0) continue;
                Drivability.OsmEdge[] edges = mappedNet.OsmEdges.Where(e => paths || ClassOf(e.Highway) == @class).ToArray();
                var truth = new SegmentGrid();
                var planned = new SegmentGrid();
                var shortPieces = new HashSet<string>(StringComparer.Ordinal);
                var shortSources = new HashSet<string>(StringComparer.Ordinal);
                var longSources = new HashSet<string>(StringComparer.Ordinal);
                var coverage = new List<(Segment Span, RoadRealismBucket Bucket, string Decision, string Reason)>();
                foreach (Drivability.OsmEdge edge in edges)
                {
                    double length = Length(edge.Line);
                    Segment[] spans = Segments(edge.Line, inner, 0, edge.SourceId).ToArray();
                    if (length < ShortRoadMetres)
                    {
                        shortSources.Add(edge.SourceId);
                        // Adaptations can reuse a source way's split ordinal for a different edge.
                        if (plannedEdgesById.TryGetValue(edge.Id, out var plannedEdge) && plannedEdge.From == edge.From && plannedEdge.To == edge.To)
                            shortPieces.Add(edge.Id);
                        if (spans.Length > 0) shortRoads.Add((@class, edge.SourceId, edge.Id, length));
                        continue;
                    }

                    longSources.Add(edge.SourceId);
                    var reason = net.Reasons.TryGetValue(edge.SourceId, out var report) ? report : default;
                    var (bucket, decision) = ClassifyLoss(reason.Outcome, reason.Reason);
                    foreach (Segment span in spans)
                    {
                        truth.Add(span);
                        coverage.Add((span, bucket, decision, reason.Reason ?? string.Empty));
                    }
                }

                shortSources.ExceptWith(longSources);
                var plannedSpans = new List<Segment>();
                foreach (Drivability.Piece piece in net.Pieces)
                {
                    if ((!paths && PlannedClass(piece) != @class) || shortPieces.Contains(piece.PieceId) || shortSources.Contains(piece.SourceId)) continue;
                    if (!widths.TryGetValue(piece.Prefab, out double width))
                        throw new InvalidOperationException("Width unavailable for planned prefab " + piece.Prefab);
                    foreach (Segment span in Segments(piece.Line, inner, width / 2d, piece.SourceId))
                    {
                        planned.Add(span);
                        plannedSpans.Add(span);
                    }
                }

                // Match only by the road class and centre lines. A report-backed merge can use the along-street allowance.
                foreach (var entry in coverage)
                {
                    bool merge = IsReportedMerge(entry.Reason);
                    foreach (var (point, metres) in entry.Span.Samples())
                    {
                        bool matched = planned.Covers(point, 0, merge ? entry.Span.Source : null, useCandidateWidth: true);
                        RoadRealismBucket bucket = matched ? RoadRealismBucket.Matched : entry.Bucket;
                        metrics.Add(bucket, metres);
                        if (!matched && entry.Decision.Length != 0)
                        {
                            var key = (@class, bucket, entry.Decision, entry.Reason);
                            explanations.TryGetValue(key, out double explained);
                            explanations[key] = explained + metres;
                        }
                    }
                }

                double precise = 0;
                var offsets = new List<(double Distance, double Metres)>();
                foreach (Segment span in plannedSpans)
                {
                    string? mergeSource = net.Reasons.TryGetValue(span.Source, out var reason) && IsReportedMerge(reason.Reason) ? span.Source : null;
                    foreach (var (point, metres) in span.Samples())
                    {
                        metrics.PlannedMetres += metres;
                        if (truth.Covers(point, span.HalfWidth, mergeSource, useCandidateWidth: false)) precise += metres;
                        if (truth.HasSegments) offsets.Add((truth.NearestDistance(point), metres));
                    }
                }

                metrics.Precision = RoadClassScore.Fraction(precise, metrics.PlannedMetres);
                offsets.Sort((a, b) => a.Distance.CompareTo(b.Distance));
                metrics.MedianOffsetMetres = Percentile(offsets, metrics.PlannedMetres / 2);
                metrics.P95OffsetMetres = Percentile(offsets, metrics.PlannedMetres * 0.95);
            }

            Drivability.Result topology = Drivability.Analyze(roadNet, attributeOds: false);
            // Drivability's edge ids belong to the adapted graph. Keep its short-edge exclusion in that graph.
            double roadInner = roadNet.HalfSize - Drivability.Net.EdgeBandMetres;
            var unscoredRoads = new HashSet<string>(roadNet.OsmEdges.Where(e => Length(e.Line) < ShortRoadMetres &&
                roadInner > 0 && Segments(e.Line, roadInner, 0, e.SourceId).Any()).Select(e => e.Id), StringComparer.Ordinal);
            return new RoadRealismScore(HashTruth(roads.SourceContext.ToCanonicalMetadata(), roadTruth, pathTruth),
                topology, unscoredRoads, classes, shortRoads, explanations);
        }

        private static InvalidOperationException UnavailableTruth(ImportResult result, Layer layer)
        {
            string? reason = result.Report.Layers.FirstOrDefault(l => l.Layer == layer)?.Entries.FirstOrDefault(e => e.Outcome == Outcome.Skipped)?.Reason;
            return new InvalidOperationException("Recorded OpenStreetMap truth unavailable for " + layer + (reason == null ? "." : ": " + reason));
        }

        private static RoadRealismClass ClassOf(string highway) => RoadSelection.ClassOf(highway) switch
        {
            RoadClasses.Highways => RoadRealismClass.MotorwayTrunk,
            RoadClasses.Arterials => RoadRealismClass.PrimarySecondary,
            _ => RoadRealismClass.Local
        };

        private static (RoadRealismBucket Bucket, string Decision) ClassifyLoss(Outcome outcome, string? reason)
        {
            // Require a whole-feature skip and a specific reason before removing length from the recall denominator.
            if (outcome != Outcome.Skipped || string.IsNullOrEmpty(reason)) return (RoadRealismBucket.Failed, string.Empty);
            if (reason!.StartsWith("no road type in the game fits", StringComparison.Ordinal) ||
                reason.StartsWith("no path type in the game fits", StringComparison.Ordinal))
                return (RoadRealismBucket.ExcusedGameLimit, "#32: use a compatible road or path type from the game catalogue");
            if (reason.IndexOf("shorter than CS2 can build", StringComparison.Ordinal) >= 0 ||
                reason.IndexOf("dead end piece is shorter than the game", StringComparison.Ordinal) >= 0)
                return (RoadRealismBucket.ExcusedGameLimit, "ADR 0003: pieces below the game’s minimum length are left out");
            if (reason.StartsWith("deferred ", StringComparison.OrdinalIgnoreCase))
                return (RoadRealismBucket.Deferred, "Import report deferral");
            if (reason.StartsWith("source coverage gap", StringComparison.OrdinalIgnoreCase))
                return (RoadRealismBucket.SourceGap, "Import report source coverage");
            return (RoadRealismBucket.Failed, string.Empty);
        }

        private static bool IsReportedMerge(string reason) =>
            Drivability.CausesOf(reason).Any(c => c.StartsWith("junction merge ", StringComparison.Ordinal)
                || c.StartsWith("divided road merged ", StringComparison.Ordinal)
                || c.StartsWith("raised decks merged ", StringComparison.Ordinal));

        private static double? Percentile(List<(double Distance, double Metres)> samples, double target)
        {
            foreach (var sample in samples)
                if ((target -= sample.Metres) <= 0) return sample.Distance;
            return samples.Count == 0 ? (double?)null : samples[samples.Count - 1].Distance;
        }

        private static double Length(RoadPoint[] line)
        {
            double metres = 0;
            for (int i = 1; i < line.Length; i++) metres += new Segment(line[i - 1], line[i], 0, string.Empty).Length;
            return metres;
        }

        private static IEnumerable<Segment> Segments(RoadPoint[] line, double inner, double halfWidth, string source)
        {
            for (int i = 1; i < line.Length; i++)
            {
                RoadPoint a = line[i - 1], b = line[i];
                double dx = b.X - a.X, dz = b.Z - a.Z, from = 0, to = 1;
                if (!Clip(a.X, dx, inner, ref from, ref to) || !Clip(a.Z, dz, inner, ref from, ref to)) continue;
                if (to > from && (dx != 0 || dz != 0))
                    yield return new Segment(new RoadPoint(a.X + from * dx, a.Z + from * dz),
                        new RoadPoint(a.X + to * dx, a.Z + to * dz), halfWidth, source);
            }
        }

        private static bool Clip(double start, double delta, double limit, ref double from, ref double to)
        {
            if (delta == 0) return Math.Abs(start) <= limit;
            double a = (-limit - start) / delta, b = (limit - start) / delta;
            from = Math.Max(from, Math.Min(a, b));
            to = Math.Min(to, Math.Max(a, b));
            return from <= to;
        }

        private static string HashTruth(string context, Drivability.Net roads, Drivability.Net? paths)
        {
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes);
            writer.Write(context);
            WriteNet(roads);
            WriteNet(paths);
            writer.Flush();
            bytes.Position = 0;
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));

            void WriteNet(Drivability.Net? net)
            {
                writer.Write(net?.OsmEdges.Count ?? -1);
                if (net == null) return;
                foreach (Drivability.OsmEdge edge in net.OsmEdges)
                {
                    writer.Write(edge.Id);
                    writer.Write(edge.SourceId);
                    writer.Write(edge.From);
                    writer.Write(edge.To);
                    writer.Write(edge.Highway);
                    writer.Write(edge.Name);
                    writer.Write(edge.OneWay);
                    writer.Write(edge.Level);
                    writer.Write(edge.Line.Length);
                    foreach (RoadPoint point in edge.Line)
                    {
                        writer.Write(point.X);
                        writer.Write(point.Z);
                    }
                }
            }
        }

        private readonly struct Segment
        {
            public Segment(RoadPoint a, RoadPoint b, double halfWidth, string source)
            {
                A = a; B = b; HalfWidth = halfWidth; Source = source;
                double x = b.X - a.X, z = b.Z - a.Z;
                Length = Math.Sqrt(x * x + z * z);
            }

            public RoadPoint A { get; }
            public RoadPoint B { get; }
            public string Source { get; }
            public double Length { get; }
            public double HalfWidth { get; }

            public IEnumerable<(RoadPoint Point, double Metres)> Samples()
            {
                int count = (int)Math.Ceiling(Length / SampleMetres);
                for (int i = 0; i < count; i++)
                {
                    double t = (i + 0.5) / count;
                    yield return (new RoadPoint(A.X + t * (B.X - A.X), A.Z + t * (B.Z - A.Z)), Length / count);
                }
            }

            public (double EndGap, double Side) Offset(RoadPoint point)
            {
                double ux = (B.X - A.X) / Length, uz = (B.Z - A.Z) / Length;
                double x = point.X - A.X, z = point.Z - A.Z;
                double along = ux * x + uz * z;
                return (Math.Max(0, Math.Max(-along, along - Length)), Math.Abs(uz * x - ux * z));
            }
        }

        private sealed class SegmentGrid
        {
            private const double CellMetres = 32;
            private readonly Dictionary<(int X, int Z), List<Segment>> _cells = new Dictionary<(int, int), List<Segment>>();
            private double _maxHalfWidth;
            public bool HasSegments => _cells.Count != 0;

            public void Add(Segment span)
            {
                if (span.Length == 0) return;
                _maxHalfWidth = Math.Max(_maxHalfWidth, span.HalfWidth);
                for (int x = Cell(Math.Min(span.A.X, span.B.X)); x <= Cell(Math.Max(span.A.X, span.B.X)); x++)
                    for (int z = Cell(Math.Min(span.A.Z, span.B.Z)); z <= Cell(Math.Max(span.A.Z, span.B.Z)); z++)
                    {
                        if (!_cells.TryGetValue((x, z), out var spans)) _cells.Add((x, z), spans = new List<Segment>());
                        spans.Add(span);
                    }
            }

            public bool Covers(RoadPoint point, double halfWidth, string? mergeSource, bool useCandidateWidth)
            {
                double range = Drivability.CoverMetres + (useCandidateWidth ? _maxHalfWidth : halfWidth);
                if (mergeSource != null) range = Math.Max(range, StreetScores.MaximumMergeMove + StreetScores.MaximumEndMove);
                foreach (Segment span in Near(point, range))
                {
                    var (endGap, side) = span.Offset(point);
                    if (span.Source == mergeSource)
                    {
                        if (endGap <= StreetScores.MaximumMergeMove && side <= StreetScores.MaximumEndMove) return true;
                    }
                    else
                    {
                        double tolerance = Drivability.CoverMetres + (useCandidateWidth ? span.HalfWidth : halfWidth);
                        if (endGap * endGap + side * side <= tolerance * tolerance) return true;
                    }
                }
                return false;
            }

            public double NearestDistance(RoadPoint point)
            {
                double best = double.PositiveInfinity;
                for (double range = CellMetres; ; range *= 2)
                {
                    foreach (Segment span in Near(point, range))
                    {
                        var (endGap, side) = span.Offset(point);
                        best = Math.Min(best, endGap * endGap + side * side);
                    }
                    // A closer segment cannot lie wholly outside the searched square.
                    if (best <= range * range) return Math.Sqrt(best);
                }
            }

            private IEnumerable<Segment> Near(RoadPoint point, double range)
            {
                for (int x = Cell(point.X - range); x <= Cell(point.X + range); x++)
                    for (int z = Cell(point.Z - range); z <= Cell(point.Z + range); z++)
                        if (_cells.TryGetValue((x, z), out var spans))
                            foreach (Segment span in spans) yield return span;
            }

            private static int Cell(double value) => (int)Math.Floor(value / CellMetres);
        }
    }
}
