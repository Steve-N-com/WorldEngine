using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Realism;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Tests
{
    internal static class RealismTests
    {
        public static async Task<int> Run()
        {
            int checks = BenchmarkComparisonFlagsMetricsOutsideTolerance();
            checks += await SelectedRoadsUseThePlayableInterior();
            checks += await RoundaboutPlacementKeepsTheMappedRoadTruth();
            checks += await PathTruthSurvivesAnUnavailablePathCatalogue();
            checks += await UnavailableLayersSayWhy();
            checks += await DryChannelsNeedTheirOwnReportReason();

            TestPlace place = TestPlaces.Davis;
            if (!Directory.Exists(Path.Combine(TestPlaces.RecordingFolder(place), "requests")))
            {
                PlaceSuites.Skip(TestPlaces.SuiteName(place), place);
                return checks;
            }

            (ImportResult result, ImportRequest request, ISourceData source) = await RealismCommand.Plan(place);
            var scored = await PlaceRealismScore.MeasureAsync(result, request, source, CancellationToken.None);
            LayerRealismScore ground = scored.Layers[Layer.Ground];
            Check(ground.Score > 90, "Davis retains most of its recorded coarse ground classes");
            Check(ground.Metrics["crop_truth_cells"] > 10000 && ground.Metrics["built_truth_cells"] > 10000,
                "Davis has independently counted crop and built-up truth cells");
            string[] rows = RealismCommand.Rows(place.Name, result, scored, new DateTime(2026, 12, 7)).ToArray();
            Check(rows.Contains("version\t" + PlaceRealismScore.Version) &&
                rows.Any(r => r.StartsWith("place_score\t", StringComparison.Ordinal)) &&
                rows.Count(r => r.StartsWith("layer_score\t", StringComparison.Ordinal)) == 4,
                "recorded TSV contains the version, place score and all four Layer rows");
            Check(rows.Any(r => r.StartsWith("layer_metric\tWater\tinland_iou\t", StringComparison.Ordinal)) &&
                rows.Any(r => r.StartsWith("layer_metric\tTrees\twooded_cell_iou\t", StringComparison.Ordinal)) &&
                rows.Any(r => r.StartsWith("layer_metric\tGround\tclass_agreement\t", StringComparison.Ordinal)),
                "recorded TSV contains the new water, tree and ground metrics");

            Check(rows.All(r => !r.StartsWith("tier2_", StringComparison.Ordinal)),
                "the original recording can still be scored by itself");
            var missingCanopy = await PlaceRealismScore.MeasureAsync(result, request, source, CancellationToken.None, new DryTiles());
            Check(missingCanopy.CanopyTrees?.Status == RealismStatus.SourceGap && missingCanopy.TruthHash == scored.TruthHash,
                "missing canopy is a source gap with the same tier-one truth");
            checks += 2;

            string surfaceWaterFolder = TestPlaces.SurfaceWaterRecordingFolder(place);
            if (Directory.Exists(Path.Combine(surfaceWaterFolder, "requests")))
            {
                var surfaceWater = new RecordedSourceData(surfaceWaterFolder);
                var withSurfaceWater = await PlaceRealismScore.MeasureAsync(result, request, source,
                    CancellationToken.None, surfaceWaterSource: surfaceWater);
                LayerRealismScore water = withSurfaceWater.SurfaceWater!;
                string[] waterRows = RealismCommand.Rows(place.Name, result, withSurfaceWater, new DateTime(2026, 12, 7)).ToArray();
                Check(rows.All(waterRows.Contains) && water.Weight == 0,
                    "independent JRC truth preserves the tier-one score, fingerprint and truth");
                Check(water.Metrics["known_sample_share"] > 0.99 && water.Metrics["inland_truth_m2"] > 0 &&
                    water.Metrics["sea_excluded_cells"] == 0 && water.TruthHash != null,
                    "the Davis JRC recording covers inland water and keeps valid zero occurrence");
                Check(waterRows.Any(row => row.StartsWith("tier2_layer_metric\tWater (JRC)\tinland_iou\t", StringComparison.Ordinal)),
                    "the independent JRC reference prints the inland overlap");
                checks += 3;
            }

            string canopyFolder = TestPlaces.CanopyRecordingFolder(place);
            if (Directory.Exists(Path.Combine(canopyFolder, "requests")))
            {
                var canopySource = new RecordedSourceData(canopyFolder);
                PlaceRealismScore withCanopy = await PlaceRealismScore.MeasureAsync(result, request, source, CancellationToken.None, canopySource);
                string[] canopyRows = RealismCommand.Rows(place.Name, result, withCanopy, new DateTime(2026, 12, 7)).ToArray();
                Check(rows.All(canopyRows.Contains), "independent canopy truth preserves the tier-one score, fingerprint and truth");
                Check(canopyRows.Any(r => r.StartsWith("tier2_layer_score\tTrees (CHMv2)\t", StringComparison.Ordinal) &&
                    r.Split('\t')[4] == "Scored"), "Davis has a scored independent canopy reference");
                Check(canopyRows.Any(r => r.StartsWith("tier2_layer_metric\tTrees (CHMv2)\tmean_absolute_error\t", StringComparison.Ordinal)),
                    "the canopy reference prints the tree cover error");
                Check(withCanopy.CanopyTrees!.Metrics["known_sample_share"] == 1 &&
                    withCanopy.CanopyTrees.Metrics["truth_tree_fraction"] is > 0.10 and < 0.15,
                    "the Davis canopy recording preserves valid zero height and separates it from trees");
                checks += 4;
            }
            RoadRealismScore original = scored.Roads!;
            double? weighted = (40 * original.Score + 25 * scored.Layers[Layer.Trees].Score + 10 * ground.Score) / 75;
            Check(scored.Layers[Layer.Water].Status == RealismStatus.TinyTruth && weighted.HasValue &&
                Math.Abs(scored.PlaceScore!.Value - weighted.Value) < 1e-10,
                "the recorded dry place redistributes Water's weight across the three remaining Layers");
            double recall = original.Classes[RoadRealismClass.Local].Recall ?? 0;
            Check(recall > 0.5, "Davis has measured local-road recall above 50%");
            Check(original.ShortRoads.Count > 0 && original.ShortRoads[0].Metres < 16,
                "the score lists the short mapped roads separately");

            result.Plan.Roads!.Submissions = Array.Empty<RoadSubmission>();
            RoadRealismScore broken = RoadRealismScore.Measure(result, request);
            Check(broken.Classes[RoadRealismClass.Local].Recall == 0, "removing the planned roads drops local recall to zero");
            Check(broken.TruthHash == original.TruthHash, "deleting roads leaves the source truth hash unchanged");

            await DensityDoesNotDriveTreeFidelity(place);
            return checks + PlaceSuites.Ran(TestPlaces.SuiteName(place), 13);
        }


        private static int BenchmarkComparisonFlagsMetricsOutsideTolerance()
        {
            string[] baseline =
            {
                "version\trealism-score/2", "truth_hash\tfrozen",
                "place_score\t90", "layer_score\tWater\t85\t25\tScored\t0.05",
                "layer_metric\tWater\tsea_iou\t0.8", "layer_metric\tTrees\tpearson_correlation\tn/a",
                "lost_edges\t100",
                "local\t0.9\t0.95\t0.5\t2\t1000\t1000\t900\t0\t0\t0\t100\t0"
            };
            string[] current =
            {
                "version\trealism-score/2", "truth_hash\tfrozen",
                "place_score\t89", "layer_score\tWater\t87\t25\tScored\t0.07",
                "layer_metric\tWater\tsea_iou\t0.789", "layer_metric\tTrees\tpearson_correlation\t0.5",
                "lost_edges\t105",
                "local\t0.9\t0.95\t0.5\t2.75\t1000\t1000\t900\t0\t0\t0\t100\t0"
            };

            string[] warnings = RealismBaseline.Compare(baseline, current).ToArray();
            Check(warnings.SequenceEqual(new[]
            {
                "baseline_change\tWater.score\t85\t87\t1",
                "baseline_change\tWater.excused_share\t0.05\t0.07\t0.01",
                "baseline_change\tWater.sea_iou\t0.8\t0.789\t0.01",
                "baseline_change\tTrees.pearson_correlation\tn/a\t0.5\tavailability",
                "baseline_change\tlocal.p95_offset_m\t2\t2.75\t0.5"
            }), "only metrics outside the threshold or newly available are flagged");

            Check(RealismBaseline.Compare(baseline, current.Select(row => row.Replace("realism-score/2", PlaceRealismScore.Version)))
                .Single().Contains("score version", StringComparison.Ordinal), "different score versions cannot be compared");
            Check(RealismBaseline.Compare(baseline, current.Select(row => row.Replace("truth_hash\tfrozen", "truth_hash\tchanged")))
                .Single().Contains("truth hash", StringComparison.Ordinal), "different recorded truth cannot be compared");
            return 3;
        }

        private static async Task DensityDoesNotDriveTreeFidelity(TestPlace place)
        {
            var source = new RecordedSourceData(TestPlaces.RecordingFolder(place), allowSameArea: true);
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Trees }, place.MapSizeMetres)
            {
                TreeDensity = TreeDensity.Low
            };
            ImportResult low = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            LayerRealismScore lowScore = (await PlaceRealismScore.MeasureAsync(low, request, source, CancellationToken.None)).Layers[Layer.Trees];
            request.TreeDensity = TreeDensity.High;
            ImportResult high = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            LayerRealismScore highScore = (await PlaceRealismScore.MeasureAsync(high, request, source, CancellationToken.None)).Layers[Layer.Trees];
            Check(lowScore.Score.HasValue && highScore.Score.HasValue, "Davis has scored tree cover at both density settings");
            Check(high.Plan.Trees!.Count > 3 * low.Plan.Trees!.Count, "the test changed actual tree density");
            Check(lowScore.TruthHash == highScore.TruthHash, "a density choice changes the plan and preserves the tree truth");
            Console.WriteLine($"Davis normalized tree score: Low {lowScore.Score:F6}, High {highScore.Score:F6}");
            Check(Math.Abs(lowScore.Score!.Value - highScore.Score!.Value) < 2.5,
                $"low and high settings are within 2.5 points ({lowScore.Score}, {highScore.Score})");
        }

        private static async Task<int> UnavailableLayersSayWhy()
        {
            var source = new RoadsCleanupTests.SyntheticOsm();
            var request = new ImportRequest(45, 7, new[] { Layer.Water }, 2000);
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            PlaceRealismScore score = await PlaceRealismScore.MeasureAsync(result, request, source, CancellationToken.None);
            Check(score.Layers[Layer.Water].Status == RealismStatus.SourceGap, "absent water data is a source gap, not a tiny Layer");
            Check(score.Layers[Layer.Trees].Status == RealismStatus.Disabled, "unchecked trees are reported as disabled");
            Check(score.PlaceScore == null, "a place with no scorable Layers has no place score");
            var drySource = new DryTiles();
            result = await ImportPlanner.PlanAsync(request, drySource, null, CancellationToken.None);
            score = await PlaceRealismScore.MeasureAsync(result, request, drySource, CancellationToken.None);
            Check(score.Layers[Layer.Water].Status == RealismStatus.TinyTruth, "successfully read water tiles with no mapped water meet the tiny-truth rule");
            Check(score.Layers[Layer.Water].TruthHash != null, "an observed dry map has a hashed truth grid");
            var missingSurfaceWater = await PlaceRealismScore.MeasureAsync(result, request, drySource,
                CancellationToken.None, surfaceWaterSource: drySource);
            Check(missingSurfaceWater.SurfaceWater?.Status == RealismStatus.SourceGap &&
                missingSurfaceWater.SurfaceWater.Weight == 0 && missingSurfaceWater.PlaceScore == score.PlaceScore &&
                missingSurfaceWater.TruthHash == score.TruthHash,
                "an unavailable JRC recording gives a zero-weight source gap with the same tier-one results");
            return 6;
        }

        private static async Task<int> DryChannelsNeedTheirOwnReportReason()
        {
            var source = new DryTiles();
            var request = new ImportRequest(45, 7, new[] { Layer.Water }, 2000);
            CoursePoint[] Line(double z) => new[] { new CoursePoint(-150, z, double.NaN), new CoursePoint(150, z, double.NaN) };
            CoursePoint[] line = Line(-50);
            var water = new WaterPlan(1, 2000, new[] { false }, Array.Empty<WaterBody>(), dryChannels: new[] { line });
            var other = new ReportEntry(Outcome.Approximated, "Unrelated stream", "carved as a dry channel because the game cannot hold its water");
            var report = new ImportReport(new[] { new LayerReport(Layer.Water, new[] { other }) });
            var result = new ImportResult(new ImportPlan(null, water), report);
            LayerRealismScore score = (await PlaceRealismScore.MeasureAsync(result, request, source, CancellationToken.None)).Layers[Layer.Water];
            Check(score.Metrics["dry_channel_cells"] > 0, "the scorer sees dry channel geometry");
            Check(score.ExcusedShare == 0 && score.Notes.All(note => !note.Contains(other.Feature)),
                "another channel's report reason cannot excuse any cells here");

            var linked = new ReportEntry(Outcome.Approximated, "Linked stream", "carved as a dry channel because the game cannot hold its water");
            var channels = new (IReadOnlyList<CoursePoint> Course, ReportEntry? Report)[]
            {
                (Line(50), linked),
                (line, null)
            };
            water = new WaterPlan(channels, 1, 2000, new[] { false }, Array.Empty<WaterBody>());
            report = new ImportReport(new[] { new LayerReport(Layer.Water, new[] { other, linked }) });
            result = new ImportResult(new ImportPlan(null, water), report);
            score = (await PlaceRealismScore.MeasureAsync(result, request, source, CancellationToken.None)).Layers[Layer.Water];
            Check(score.Metrics["excused_game_limit_cells"] > 0
                && score.Metrics["excused_game_limit_cells"] == score.Metrics["deferred_cells"]
                && score.Notes.Any(note => note.Contains(linked.Feature))
                && score.Notes.All(note => !note.Contains(other.Feature)),
                "only the cells of the channel with its own reason are excused; the other cells are deferred");
            return 3;
        }

        private sealed class DryTiles : ISourceData
        {
            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token) =>
                Task.FromResult(request.Identity.Provider.ProviderId.Value == "openfreemap" &&
                    request.Identity.StableResourceIdentity.StartsWith("planet/", StringComparison.Ordinal)
                    ? SourceResponse.Content(() => new MemoryStream(new byte[] { 8, 0 }))
                    : SourceResponse.Failed(null, "not in the fixture"));
        }

        private static async Task<int> SelectedRoadsUseThePlayableInterior()
        {
            var source = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -1100, 0).Node(2, 1100, 0)
                .Node(3, -50, 300).Node(4, -40, 300)
                .Node(5, -100, 400).Node(6, 100, 400)
                .Node(7, -50, -300).Node(8, 50, -300)
                .Way(1, new[] { ("highway", "primary") }, 1, 2)
                .Way(2, new[] { ("highway", "primary") }, 3, 4)
                .Way(3, new[] { ("highway", "service"), ("service", "driveway") }, 5, 6)
                .Way(4, new[] { ("highway", "footway"), ("name", "Park Walk") }, 7, 8);
            var request = new ImportRequest(45, 7, new[] { Layer.Roads, Layer.Paths }, 2000)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                DetailLevel = DetailLevel.Streets,
                RoadRetryPause = TimeSpan.Zero
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            result.Plan.Roads!.Submissions = result.Plan.Roads.Submissions.Where(road => road.SourceId != "osm:way:2").ToArray();
            RoadRealismScore score = RoadRealismScore.Measure(result, request);
            RoadClassScore primary = score.Classes[RoadRealismClass.PrimarySecondary];
            Check(Math.Abs(primary.TruthMetres - 1920) < 0.01, "the 40 m edge band and short roads leave 1920 m of arterial truth");
            Check(score.Classes[RoadRealismClass.Local].Recall == null, "an excluded driveway contributes no local-road truth");
            Check(Math.Abs(score.Classes[RoadRealismClass.Paths].TruthMetres - 100) < 0.01, "Paths scores the selected footway without counting context roads");
            Check(score.ShortRoads.Single().SourceId == "osm:way:2", "a short arterial is listed at its source id");
            Check(score.LostEdges == 0 && score.DrivabilityLostEdges == 1, "an unbuilt 10 m edge is visible in the raw check and omitted from scored lost edges");
            Check(score.Score == 100, "a fully matching road and path plan scores 100 even when the short road was unbuilt");

            foreach (RoadSubmission road in result.Plan.Roads!.Submissions.Where(road => road.SourceId == "osm:way:1"))
            {
                road.Start = North(road.Start);
                road.Control1 = North(road.Control1);
                road.Control2 = North(road.Control2);
                road.End = North(road.End);
            }
            RoadClassScore offset = RoadRealismScore.Measure(result, request).Classes[RoadRealismClass.PrimarySecondary];
            Check(offset.Recall == 1 && offset.Precision == 1, "a 17 m offset still fits 15 m plus half the arterial width");
            Check(Math.Abs((offset.MedianOffsetMetres ?? 0) - 17) < 0.01 && Math.Abs((offset.P95OffsetMetres ?? 0) - 17) < 0.01,
                "position quantiles report the measured 17 m between the two centre lines");
            ReportEntry mappedArterial = result.Report.Layers.Single(layer => layer.Layer == Layer.Roads).Entries
                .Single(entry => entry.Feature.StartsWith("road osm:way:1 ", StringComparison.Ordinal));
            ImportReport merged = result.Report.WithFeatureOutcome(Layer.Roads,
                new ReportEntry(Outcome.Approximated, mappedArterial.Feature, "a piece's end moved 10 m onto a merged junction"));
            RoadClassScore moved = RoadRealismScore.Measure(new ImportResult(result.Plan, merged), request)
                .Classes[RoadRealismClass.PrimarySecondary];
            Check(moved.Recall == 0 && moved.Precision == 0, "a reported merge still cannot move the arterial 17 m sideways");
            return 9;

            static RoadPoint North(RoadPoint at) => new RoadPoint(at.X, at.Z + 17);
        }

        private static async Task<int> RoundaboutPlacementKeepsTheMappedRoadTruth()
        {
            ImportRequest Request(params Layer[] layers) => new ImportRequest(45, 7, layers, 2000)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                DetailLevel = DetailLevel.Everything,
                RoadRetryPause = TimeSpan.Zero
            };

            // The footway passes through a mapped ring node, leaving one arm shorter than 16 m.
            RoadsCleanupTests.SyntheticOsm Source() => RoundaboutsTests.FourArmRing(14)
                .Node(20, 10, 21).Node(21, 60, 10).Way(200, "footway", 20, 11, 21);

            var ringRequest = Request(Layer.Roads, Layer.Paths);
            ImportResult ring = await ImportPlanner.PlanAsync(ringRequest, Source(), null, CancellationToken.None);
            var objectRequest = Request(Layer.Roads, Layer.Roundabouts, Layer.Paths);
            ImportResult roundabout = await ImportPlanner.PlanAsync(objectRequest, Source(), null, CancellationToken.None);
            Check(ring.Plan.Roads!.Submissions.Any(s => s.SourceId == "osm:way:100") &&
                roundabout.Plan.Roundabouts!.Roundabouts.Count == 1 &&
                roundabout.Plan.Roads!.Submissions.All(s => s.SourceId != "osm:way:100"),
                "the same mapped ring is a road without Roundabouts and a game object with it");

            RoadRealismScore ringScore = RoadRealismScore.Measure(ring, ringRequest);
            RoadRealismScore roundaboutScore = RoadRealismScore.Measure(roundabout, objectRequest);
            Check(ringScore.TruthHash == roundaboutScore.TruthHash, "using a roundabout object preserves the recorded road truth hash");
            double mappedMetres = 4 * (300 - 14) + 8 * 28 * Math.Sin(Math.PI / 8);
            Check(Math.Abs(ringScore.Classes[RoadRealismClass.Local].TruthMetres - mappedMetres) < 0.01 &&
                Math.Abs(roundaboutScore.Classes[RoadRealismClass.Local].TruthMetres - mappedMetres) < 0.01,
                "road truth length includes the four mapped approaches and the octagonal ring in both scores");
            Check(Math.Abs(ringScore.Classes[RoadRealismClass.Paths].TruthMetres - 50.1) < 0.01 &&
                Math.Abs(roundaboutScore.Classes[RoadRealismClass.Paths].TruthMetres - 50.1) < 0.01 &&
                ringScore.ShortRoads.Single().SourceId == "osm:way:200" &&
                roundaboutScore.ShortRoads.Single().SourceId == "osm:way:200",
                "the short footway arm at the mapped road junction is excluded in both scores");
            return 4;
        }

        private static async Task<int> PathTruthSurvivesAnUnavailablePathCatalogue()
        {
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            ImportRequest Request(RoadCatalogue types) => new ImportRequest(45, 7, new[] { Layer.Roads, Layer.Paths }, 2000)
            {
                RoadCatalogue = types,
                DetailLevel = DetailLevel.Everything,
                RoadRetryPause = TimeSpan.Zero
            };
            RoadsCleanupTests.SyntheticOsm Source() => new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 300, 0).Node(4, 0, -90).Node(5, 0, 90)
                .Way(10, "residential", 1, 2, 3).Way(20, "footway", 4, 2, 5);

            ImportRequest normalRequest = Request(catalogue);
            ImportRequest roadOnlyRequest = Request(new RoadCatalogue(catalogue.GameVersion, catalogue.Types));
            ImportResult normal = await ImportPlanner.PlanAsync(normalRequest, Source(), null, CancellationToken.None);
            ImportResult missing = await ImportPlanner.PlanAsync(roadOnlyRequest, Source(), null, CancellationToken.None);
            Check(normal.Plan.Paths?.Network.Submissions.Count > 0 && missing.Plan.Paths == null,
                "the same paths are planned only with a catalogue that supplies path types");

            RoadRealismScore normalScore = RoadRealismScore.Measure(normal, normalRequest);
            RoadRealismScore missingScore = RoadRealismScore.Measure(missing, roadOnlyRequest);
            RoadClassScore paths = missingScore.Classes[RoadRealismClass.Paths];
            Check(missingScore.TruthHash == normalScore.TruthHash && paths.TruthMetres == normalScore.Classes[RoadRealismClass.Paths].TruthMetres,
                "the unavailable path plan preserves the recorded truth hash and path length");
            Check(paths.TruthMetres > 0 && paths.PlannedMetres == 0 && paths.Recall == 0 &&
                paths.Metres(RoadRealismBucket.Failed) == paths.TruthMetres,
                "recorded paths without a path plan are scored as failed coverage");
            return 3;
        }

        private static void Check(bool ok, string what)
        {
            if (!ok) throw new Exception("Realism: " + what);
        }
    }
}
