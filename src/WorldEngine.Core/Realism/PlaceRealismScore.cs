using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Water;

namespace WorldEngine.Core.Realism
{
    internal enum RealismStatus { Scored, Disabled, TinyTruth, SourceGap, NoComparableTruth }

    internal sealed class LayerRealismScore
    {
        public LayerRealismScore(int weight) => Weight = weight;

        public int Weight { get; }
        public RealismStatus Status { get; set; }
        public string Reason { get; set; } = string.Empty;
        public double? Score { get; set; }
        public string? TruthHash { get; set; }
        public double? ExcusedShare { get; set; }
        public Dictionary<string, double?> Metrics { get; } = new Dictionary<string, double?>(StringComparer.Ordinal);
        public List<string> Notes { get; } = new List<string>();

        public void Omit(RealismStatus status, string reason)
        {
            Status = status;
            Reason = reason;
        }

        public void Cells(int matched, int excused, int deferred, int gap, int failed)
        {
            Metrics["matched_cells"] = matched;
            Metrics["excused_game_limit_cells"] = excused;
            Metrics["deferred_cells"] = deferred;
            Metrics["source_gap_cells"] = gap;
            Metrics["failed_cells"] = failed;
            ExcusedShare = Portion(excused, matched + excused + deferred + gap + failed);
        }

        public static double? Portion(double part, double total) => total > 0 ? part / total : (double?)null;
    }

    /// <summary>Fidelity of an offline plan to the same recorded inputs, measured at Scale 1:1.</summary>
    internal sealed partial class PlaceRealismScore
    {
        public const string Version = "realism-score/4";
        private const double TinyShare = 0.005;
        private const int WaterMetres = 10;

        public const string CanopyVersion = "canopy-realism/1";
        public LayerRealismScore? CanopyTrees { get; private set; }

        public RoadRealismScore? Roads { get; private set; }
        public IReadOnlyDictionary<Layer, LayerRealismScore> Layers => _layers;
        public double? PlaceScore
        {
            get
            {
                var scored = _layers.Values.Where(l => l.Status == RealismStatus.Scored && l.Score != null).ToArray();
                return LayerRealismScore.Portion(scored.Sum(l => l.Weight * l.Score!.Value), scored.Sum(l => l.Weight));
            }
        }

        public string TruthHash => Hash(Encoding.UTF8.GetBytes(string.Join("\n", _layers.Select(l => l.Key + "\t" + (l.Value.TruthHash ?? l.Value.Status.ToString())))));

        private readonly Dictionary<Layer, LayerRealismScore> _layers = new Dictionary<Layer, LayerRealismScore>
        {
            { Layer.Roads, new LayerRealismScore(40) },
            { Layer.Water, new LayerRealismScore(25) },
            { Layer.Trees, new LayerRealismScore(25) },
            { Layer.Ground, new LayerRealismScore(10) }
        };

        public static async Task<PlaceRealismScore> MeasureAsync(ImportResult result, ImportRequest request, ISourceData source, CancellationToken token,
            ISourceData? canopySource = null, ISourceData? surfaceWaterSource = null)
        {
            if (request.Scale != 1d) throw new ArgumentException("Realism is measured at Scale 1:1.", nameof(request));
            var context = MapCoordinateContext.CreateSquare(request.Centre, request.RealWorldWidthMetres, 0d, request.Scale);
            var score = new PlaceRealismScore();
            foreach (var layer in score._layers)
                if (!request.Includes(layer.Key)) layer.Value.Omit(RealismStatus.Disabled, "the Layer is off");

            if (request.Includes(Layer.Roads)) score.MeasureRoads(result, request);
            WaterMap? water = null;
            if (request.Includes(Layer.Water))
                water = await MeasureWater(score._layers[Layer.Water], result, context, source, token).ConfigureAwait(false);
            if (request.Includes(Layer.Trees) || request.Includes(Layer.Ground))
                await score.MeasureLand(result, request, context, source, token).ConfigureAwait(false);
            if (canopySource != null && request.Includes(Layer.Trees))
                score.CanopyTrees = await MeasureCanopy(result, request, context, canopySource, token).ConfigureAwait(false);
            if (surfaceWaterSource != null && request.Includes(Layer.Water))
                score.SurfaceWater = await MeasureSurfaceWater(result, context, water, surfaceWaterSource, token).ConfigureAwait(false);
            return score;
        }

        private void MeasureRoads(ImportResult result, ImportRequest request)
        {
            LayerRealismScore layer = _layers[Layer.Roads];
            if (result.Plan.Roads?.Source != RoadSource.OpenStreetMap || result.Plan.Roads.SourceDataset == null || result.Plan.Roads.SourceGraph == null ||
                result.Plan.Roads.SourceContext == null)
            {
                layer.Omit(RealismStatus.SourceGap, Missing(result, Layer.Roads, "recorded OpenStreetMap roads are unavailable"));
                return;
            }

            RoadRealismScore roads = RoadRealismScore.Measure(result, request);
            Roads = roads;
            layer.Score = roads.Score;
            layer.TruthHash = roads.TruthHash;
            layer.ExcusedShare = LayerRealismScore.Portion(roads.Classes.Values.Sum(c => c.Metres(RoadRealismBucket.ExcusedGameLimit)),
                roads.Classes.Values.Sum(c => c.TruthMetres));
            layer.Metrics["topology_factor"] = roads.TopologyFactor;
            if (roads.Score == null) layer.Omit(RealismStatus.NoComparableTruth, "no scorable road or path length remains after exclusions");
            if (!request.Includes(Layer.Paths))
                layer.Notes.Add("Paths are off.");
            else if (result.Plan.Paths?.SourceTruth.HasValue != true || result.Plan.Paths.Network.Source != RoadSource.OpenStreetMap)
                layer.Notes.Add(Missing(result, Layer.Paths, "the Paths Layer did not produce an OpenStreetMap plan"));
        }

        private static async Task<WaterMap?> MeasureWater(LayerRealismScore layer, ImportResult result,
            MapCoordinateContext context, ISourceData source, CancellationToken token)
        {
            int n = InteriorCells(context, WaterMetres);
            if (n <= 0)
            {
                layer.Omit(RealismStatus.NoComparableTruth, "no 10 m cells fit inside the playable interior");
                return null;
            }

            WaterMap truth;
            try
            {
                truth = await WaterLayer.ReadMapAsync(context, source, n, token, n * (double)WaterMetres).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                layer.Omit(RealismStatus.SourceGap, Missing(result, Layer.Water, ex.Message));
                layer.Cells(0, 0, 0, checked(n * n), 0);
                return null;
            }

            WaterPlan? plan = result.Plan.Water;
            var dryReasons = new HashSet<ReportEntry>();
            var classes = new byte[truth.Classes.Length];
            int[] reference = new int[3], planned = new int[3], overlap = new int[3];
            int dry = 0, dryGameLimit = 0, matched = 0, failed = 0, mappedWater = 0;
            for (int row = 0; row < n; row++)
            {
                token.ThrowIfCancellationRequested();
                double z = Centre(n, row, WaterMetres);
                for (int col = 0; col < n; col++)
                {
                    double x = -Centre(n, col, WaterMetres);
                    int i = row * n + col;
                    // Recorded polygons carry area. The recording gives centre lines without widths as well.
                    int expected = truth.Classes[i] == WaterClass.Ocean ? 1 : truth.Classes[i] == WaterClass.None ? 0 : 2;
                    int actual = plan?.IsSeaAt(x, z) == true ? 1 : (plan?.SeedDepthAt(x, z) ?? 0) > 0 ? 2 : 0;
                    classes[i] = (byte)expected;
                    reference[expected]++;
                    planned[actual]++;
                    if (expected == actual) overlap[expected]++;
                    if (expected != 0) mappedWater++;
                    if (expected != 0 || actual != 0)
                    {
                        if (expected == actual) matched++;
                        else failed++;
                    }
                    else if (plan != null && plan.DistanceToDryChannel(x, z, 0, out ReportEntry? decision) == 0)
                    {
                        dry++;
                        if (decision != null)
                        {
                            dryGameLimit++;
                            dryReasons.Add(decision);
                        }
                    }
                }
            }

            int wetUnion = matched + failed;
            for (int kind = 1; kind <= 2; kind++)
            {
                string name = kind == 1 ? "sea" : "inland";
                layer.Metrics[name + "_truth_m2"] = reference[kind] * (double)(WaterMetres * WaterMetres);
                layer.Metrics[name + "_planned_m2"] = planned[kind] * (double)(WaterMetres * WaterMetres);
                layer.Metrics[name + "_iou"] = LayerRealismScore.Portion(overlap[kind], reference[kind] + planned[kind] - overlap[kind]);
                layer.Metrics[name + "_area_ratio"] = LayerRealismScore.Portion(planned[kind], reference[kind]);
            }
            double mapShare = mappedWater / (double)classes.Length;
            layer.Metrics["truth_share"] = mapShare;
            layer.Metrics["dry_channels"] = plan?.DryChannels.Count ?? 0;
            layer.Metrics["dry_channel_cells"] = dry;
            layer.Metrics["source_waterway_lines"] = truth.Lines.Count;
            layer.Cells(matched, dryGameLimit, dry - dryGameLimit, 0, failed);
            layer.Notes.Add("Water area uses OSM polygons. Waterway centre lines do not establish area; dry channels are reported separately from wet-cell overlap.");
            layer.Notes.AddRange(dryReasons.GroupBy(e => e.Reason, StringComparer.Ordinal)
                .Select(g => (g.Count() == 1 ? g.First().Feature : g.Count() + " dry-channel report entries") + " — " + g.Key)
                .OrderBy(s => s, StringComparer.Ordinal));
            layer.TruthHash = Hash(classes);
            layer.Score = LayerRealismScore.Portion(100d * matched, wetUnion);
            if (mapShare < TinyShare)
                layer.Omit(RealismStatus.TinyTruth, "recorded water is under 0.5% of the playable interior");
            return truth;
        }

        private static int InteriorCells(MapCoordinateContext context, int cellMetres) =>
            (int)Math.Floor((context.GeometryProfile.Cs2WidthMeters - 2 * Drivability.Net.EdgeBandMetres) / cellMetres);

        private static double Centre(int cells, int index, int metres) => (cells / 2d - index - 0.5) * metres;

        private static IEnumerable<ReportEntry> Entries(ImportResult result, Layer layer) =>
            result.Report.Layers.FirstOrDefault(l => l.Layer == layer)?.Entries ?? Array.Empty<ReportEntry>();

        private static string Missing(ImportResult result, Layer layer, string fallback) =>
            Entries(result, layer).FirstOrDefault(e => e.Outcome == Outcome.Skipped)?.Reason ?? fallback;

        private static string Hash(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }
    }
}
