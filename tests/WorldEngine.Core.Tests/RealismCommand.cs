using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Realism;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Tests
{
    internal static class RealismCommand
    {
        public static async Task<int> Run(string name)
        {
            TestPlace? place = TestPlaces.All.Concat(new[] { TestPlaces.Chongqing }).FirstOrDefault(p => p.Name == name);
            if (place == null)
            {
                Console.Error.WriteLine("Unknown recorded place " + name);
                return 2;
            }

            try
            {
                (ImportResult result, ImportRequest request, ISourceData source) = await Plan(place);
                string canopyFolder = TestPlaces.CanopyRecordingFolder(place);
                var canopy = Directory.Exists(Path.Combine(canopyFolder, "requests")) ? new RecordedSourceData(canopyFolder) : null;
                if (canopy == null) Console.WriteLine("Canopy reference unavailable. Record it with: record " + name + " canopy");
                string surfaceWaterFolder = TestPlaces.SurfaceWaterRecordingFolder(place);
                var surfaceWater = Directory.Exists(Path.Combine(surfaceWaterFolder, "requests")) ? new RecordedSourceData(surfaceWaterFolder) : null;
                if (surfaceWater == null)
                    Console.WriteLine("JRC surface-water reference unavailable. Record it with: record " + name + " surface-water");
                PlaceRealismScore score = await PlaceRealismScore.MeasureAsync(result, request, source, CancellationToken.None, canopy, surfaceWater);
                string[] rows = Rows(place.Name, result, score, DateTime.UtcNow).ToArray();
                foreach (string row in rows.Where(r => !r.StartsWith("short_road\t", StringComparison.Ordinal)
                    && !r.StartsWith("road_reason\t", StringComparison.Ordinal)
                    && !r.StartsWith("layer_note\t", StringComparison.Ordinal)))
                    Console.WriteLine(row);
                string file = Path.GetFullPath(place.Name + "-realism.tsv");
                string baseline = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Realism", Path.GetFileName(file));
                if (File.Exists(baseline))
                    foreach (string change in RealismBaseline.Compare(File.ReadLines(baseline), rows))
                        Console.WriteLine(change);
                File.WriteAllLines(file, rows);
                Console.WriteLine("Wrote " + file);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Realism for " + name + ": " + ex.Message);
                return 1;
            }
        }

        internal static async Task<int> RecordCanopy(string name)
        {
            TestPlace? place = TestPlaces.All.Append(TestPlaces.Chongqing).FirstOrDefault(p => p.Name == name);
            if (place == null)
            {
                Console.Error.WriteLine("Unknown place " + name);
                return 2;
            }

            string folder = TestPlaces.CanopyRecordingFolder(place);
            Console.WriteLine("Recording CHMv2 for " + name + " into " + folder);
            try
            {
                using var source = new DownloadedSourceData(folder, Console.WriteLine) { RefreshOldAnswers = false };
                var context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
                CanopyHeight canopy = await CanopyHeight.ReadAsync(context, source, CancellationToken.None);
                Console.WriteLine("Recorded " + canopy.TilesRead + " CHMv2 raster blocks. " + CanopyHeight.Credit);
                return canopy.TilesRead > 0 ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Canopy recording for " + name + ": " + ex.Message);
                return 1;
            }
        }

        internal static async Task<int> RecordSurfaceWater(string name)
        {
            TestPlace? place = TestPlaces.All.Append(TestPlaces.Chongqing).FirstOrDefault(p => p.Name == name);
            if (place == null)
            {
                Console.Error.WriteLine("Unknown place " + name);
                return 2;
            }

            string folder = TestPlaces.SurfaceWaterRecordingFolder(place);
            Console.WriteLine("Recording JRC surface water for " + name + " into " + folder);
            try
            {
                using var source = new DownloadedSourceData(folder, Console.WriteLine) { RefreshOldAnswers = false };
                var context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
                SurfaceWaterOccurrence water = await SurfaceWaterOccurrence.ReadAsync(context, source, CancellationToken.None);
                Console.WriteLine("Recorded " + water.BlocksRead + " JRC raster blocks. " + SurfaceWaterOccurrence.Credit);
                return water.BlocksRead > 0 ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("JRC surface-water recording for " + name + ": " + ex.Message);
                return 1;
            }
        }

        internal static async Task<(ImportResult Result, ImportRequest Request, ISourceData Source)> Plan(TestPlace place)
        {
            string folder = TestPlaces.RecordingFolder(place);
            if (!Directory.Exists(Path.Combine(folder, "requests")))
                throw new DirectoryNotFoundException("No recording at " + folder);
            string? catalogue = Environment.GetEnvironmentVariable("WORLDENGINE_CATALOGUE");
            var request = new ImportRequest(place.Latitude, place.Longitude,
                new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Paths, Layer.Roundabouts, Layer.OutsideConnections, Layer.Trees, Layer.Ground },
                place.MapSizeMetres, smoothing: Smoothing.Light)
            {
                RoadCatalogue = string.IsNullOrEmpty(catalogue) ? RoadsLayerTests.FixtureCatalogue() : RoadCatalogue.Load(catalogue),
                DetailLevel = DetailLevel.Everything,
                ForceRoadSource = RoadSource.OpenStreetMap,
                PreviewMappedGroundPaint = true,
                RoadRetryPause = TimeSpan.Zero
            };
            var source = new RecordedSourceData(folder, allowSameArea: true);
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            return (result, request, source);
        }

        internal static IEnumerable<string> Rows(string place, ImportResult result, PlaceRealismScore score, DateTime date)
        {
            yield return "version\t" + PlaceRealismScore.Version;
            yield return "place\t" + place;
            yield return "date\t" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            yield return "plan_fingerprint\t" + PlanFingerprint.Of(new object[] { result.Plan, result.Report.Layers });
            yield return "truth_hash\t" + score.TruthHash;
            yield return "reference\tfidelity to recorded OpenStreetMap and ESA WorldCover 2021";
            yield return Join("place_score", Number(score.PlaceScore));
            yield return Join("layer_table", "layer", "score", "weight", "status", "excused_share", "truth_hash", "reason");
            foreach (var row in score.Layers)
            {
                LayerRealismScore layer = row.Value;
                yield return LayerRow("layer_score", row.Key.ToString(), layer);
                if (row.Key == Layer.Water && score.SurfaceWater is LayerRealismScore surfaceWater)
                {
                    yield return Join("tier2_version", PlaceRealismScore.SurfaceWaterVersion);
                    yield return Join("tier2_reference", "JRC Global Surface Water v1.5 (occurrence >= 50%)", "Copernicus", SurfaceWaterOccurrence.Credit);
                    yield return LayerRow("tier2_layer_score", "Water (JRC)", surfaceWater);
                }
                if (row.Key == Layer.Trees && score.CanopyTrees is LayerRealismScore canopy)
                {
                    yield return Join("tier2_version", PlaceRealismScore.CanopyVersion);
                    yield return Join("tier2_reference", "Meta/WRI CHMv2 10 m p95 (height >= 5 m)", "CC BY 4.0", CanopyHeight.Credit);
                    yield return LayerRow("tier2_layer_score", "Trees (CHMv2)", canopy);
                }
            }

            foreach (var row in score.Layers)
            {
                string layer = row.Key.ToString();
                foreach (var metric in row.Value.Metrics.OrderBy(m => m.Key, StringComparer.Ordinal))
                    yield return Join("layer_metric", layer, metric.Key, Number(metric.Value));
                foreach (string note in row.Value.Notes)
                    yield return Join("layer_note", layer, Field(note));
                if (row.Key == Layer.Water && score.SurfaceWater is LayerRealismScore surfaceWater)
                    foreach (string field in ReferenceMetrics("Water (JRC)", surfaceWater)) yield return field;
                if (row.Key == Layer.Trees && score.CanopyTrees is LayerRealismScore canopy)
                    foreach (string field in ReferenceMetrics("Trees (CHMv2)", canopy)) yield return field;
            }

            if (score.Roads != null)
                foreach (string row in RoadRows(score.Roads))
                    yield return row;
        }

        private static IEnumerable<string> ReferenceMetrics(string name, LayerRealismScore layer)
        {
            foreach (var metric in layer.Metrics.OrderBy(m => m.Key, StringComparer.Ordinal))
                yield return Join("tier2_layer_metric", name, metric.Key, Number(metric.Value));
            foreach (string note in layer.Notes)
                yield return Join("tier2_layer_note", name, Field(note));
        }

        private static string LayerRow(string kind, string name, LayerRealismScore layer) =>
            Join(kind, name, Number(layer.Score), Number(layer.Weight), layer.Status.ToString(),
                Number(layer.ExcusedShare), layer.TruthHash ?? "n/a", Field(layer.Reason));

        internal static IReadOnlyList<string> RoadMetrics { get; } = new[]
        {
            "recall", "precision", "median_offset_m", "p95_offset_m", "truth_m", "planned_m",
            "matched_m", "excused_game_limit_m", "deferred_m", "source_gap_m", "failed_m", "excused_share"
        };

        private static IEnumerable<string> RoadRows(RoadRealismScore score)
        {
            yield return "road_class\t" + string.Join("\t", RoadMetrics);
            foreach (var pair in score.Classes)
            {
                RoadClassScore c = pair.Value;
                yield return Join(ClassName(pair.Key), Number(c.Recall), Number(c.Precision), Number(c.MedianOffsetMetres), Number(c.P95OffsetMetres),
                    Number(c.TruthMetres), Number(c.PlannedMetres), Number(c.Metres(RoadRealismBucket.Matched)), Number(c.Metres(RoadRealismBucket.ExcusedGameLimit)),
                    Number(c.Metres(RoadRealismBucket.Deferred)), Number(c.Metres(RoadRealismBucket.SourceGap)), Number(c.Metres(RoadRealismBucket.Failed)),
                    Number(c.ExcusedShare));
            }

            yield return "lost_edges\t" + score.LostEdges.ToString(CultureInfo.InvariantCulture);
            yield return "drivability_lost_edges\t" + score.DrivabilityLostEdges.ToString(CultureInfo.InvariantCulture);
            yield return "unexpected_joins\t" + score.UnexpectedJoins.ToString(CultureInfo.InvariantCulture);
            yield return "lost_highway_routes\t" + score.LostHighwayRoutes.ToString(CultureInfo.InvariantCulture);
            yield return "short_road_count\t" + score.ShortRoads.Count.ToString(CultureInfo.InvariantCulture);
            yield return Join("short_road", "class", "source_id", "edge_id", "metres");
            foreach (var road in score.ShortRoads)
                yield return Join("short_road", ClassName(road.Class), road.SourceId, road.EdgeId, Number(road.Metres));
            yield return Join("road_reason", "class", "bucket", "metres", "decision", "import_report_reason");
            foreach (var reason in score.Explanations.OrderBy(r => r.Key.Class).ThenBy(r => r.Key.Bucket).ThenBy(r => r.Key.Reason, StringComparer.Ordinal))
                yield return Join("road_reason", ClassName(reason.Key.Class), reason.Key.Bucket.ToString(), Number(reason.Value),
                    reason.Key.Decision, Field(reason.Key.Reason));
        }

        private static string ClassName(RoadRealismClass roadClass) => roadClass switch
        {
            RoadRealismClass.MotorwayTrunk => "motorway/trunk",
            RoadRealismClass.PrimarySecondary => "primary/secondary",
            RoadRealismClass.Local => "local",
            RoadRealismClass.Paths => "paths",
            _ => throw new ArgumentOutOfRangeException(nameof(roadClass))
        };

        private static string Field(string value) => value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        private static string Join(params string[] fields) => string.Join("\t", fields);
        private static string Number(double? value) => value?.ToString("0.######", CultureInfo.InvariantCulture) ?? "n/a";
    }
}
