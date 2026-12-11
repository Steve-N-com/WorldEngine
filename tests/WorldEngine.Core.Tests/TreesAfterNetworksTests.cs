using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Trees are applied after every network Layer and kept off planned roads: each road's curve
    /// is buffered by half its catalogue width plus a clearance margin. Without the Roads Layer
    /// trees are planted without road exclusion and the report says nothing about roads.
    /// </summary>
    internal static class TreesAfterNetworksTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += TreesAreAppliedAfterEveryNetworkLayer();
            checks += ARoadThroughAForestClearsAStripOfItsWidth();
            checks += ACurvedRoadIsClearedAlongItsCurve();
            checks += await TreesStayOffEveryRoad(TestPlaces.Davis, 15, false);
            // The dense cities: also the whole Streets plan of water, roads and trees within about
            // a minute (spec story 66), and trees kept off the bay and the canals.
            checks += await TreesStayOffEveryRoad(TestPlaces.SanFrancisco, 60, true);
            checks += await TreesStayOffEveryRoad(TestPlaces.Amsterdam, 60, true);
            checks += await WithoutTheRoadsLayerTreesArePlantedWithoutRoadExclusion();
            Console.WriteLine("Trees after networks tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int TreesAreAppliedAfterEveryNetworkLayer()
        {
            List<Layer> order = ImportPlan.ApplyOrder.ToList();
            var activeLayers = Enum.GetValues(typeof(Layer)).Cast<Layer>().Where(layer => layer != Layer.TransitStops);
            Check(order.OrderBy(layer => layer).SequenceEqual(activeLayers),
                "the apply order names every active Layer once: " + string.Join(", ", order));
            Check(order.Where(l => l != Layer.NaturalResources && l != Layer.Climate).Last() == Layer.Trees,
                "trees are applied after every network Layer: " + string.Join(", ", order));
            Check(order.IndexOf(Layer.Roads) < order.IndexOf(Layer.RoadNames) && order.IndexOf(Layer.Water) < order.IndexOf(Layer.Roads)
                && order.IndexOf(Layer.Terrain) < order.IndexOf(Layer.Water), "terrain, water, roads, road names come first in that order: " + string.Join(", ", order));
            return 3;
        }

        private static int ARoadThroughAForestClearsAStripOfItsWidth()
        {
            // An 8 m alley straight through a forest from west to east at z = 50.
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            RoadType alley = catalogue.Types.Single(t => t.PrefabId == "RoadPrefab:Alley");
            Check(alley.WidthMeters == 8, "the fixture alley is 8 m wide");
            var plan = new RoadsPlan(new[] { Straight("RoadPrefab:Alley", -1000, 50, 1000, 50) });
            KeepClear roads = NetworkCorridors.Roads(plan, catalogue);
            Check(roads.What == "roads", "the corridors are reported as roads");
            Check(NetworkCorridors.ClearanceMetres >= 1 && NetworkCorridors.ClearanceMetres <= 5, "the clearance is a few metres: " + NetworkCorridors.ClearanceMetres);

            double half = 4 + NetworkCorridors.ClearanceMetres;
            Func<double, double, TreeOrigin?> forest = (x, z) => TreeOrigin.TreeCover;
            ScatterResult cleared = TreeScatter.Scatter(2000, 2, int.MaxValue, forest, new[] { roads }, false, CancellationToken.None);
            int inside = 0, northEdge = 0, southEdge = 0;
            for (int i = 0; i < cleared.Trees.Count; i++)
            {
                double x = cleared.Trees.X(i), d = cleared.Trees.Z(i) - 50;
                if (Math.Abs(x) > 990) continue;
                if (Math.Abs(d) < half - 0.01) inside++;
                else if (d >= half && d < half + 1) northEdge++;
                else if (d <= -half && d > -half - 1) southEdge++;
            }
            Check(inside == 0, "no tree stands within " + half + " m of the alley's centreline: " + inside + " do");
            Check(northEdge > 100 && southEdge > 100, "the forest resumes right at the strip's edges: " + northEdge + " north, " + southEdge + " south");
            Check(cleared.KeptClear[0] > 0, "the cleared spots are counted for the report");
            return 6;
        }

        private static int ACurvedRoadIsClearedAlongItsCurve()
        {
            // A quarter turn from (0, -200) to (200, 0) around (200, -200), radius 200, as a bezier.
            const double k = 0.5523 * 200;
            var curve = new RoadSubmission("road", "test:curve", "test:curve:0", "RoadPrefab:Alley", "a", "b",
                new RoadPoint(0, -200), new RoadPoint(0, -200 + k), new RoadPoint(200 - k, 0), new RoadPoint(200, 0));
            KeepClear roads = NetworkCorridors.Roads(new RoadsPlan(new[] { curve }), RoadsLayerTests.FixtureCatalogue());
            double half = 4 + NetworkCorridors.ClearanceMetres;
            int inside = 0, outside = 0;
            for (int a = 1; a < 90; a++)
            {
                double angle = a * Math.PI / 180, cx = 200 - 200 * Math.Cos(angle), cz = -200 + 200 * Math.Sin(angle);
                double nx = Math.Cos(angle), nz = -Math.Sin(angle); // towards the centre
                if (roads.Contains(cx + nx * (half - 0.5), cz + nz * (half - 0.5)) && roads.Contains(cx - nx * (half - 0.5), cz - nz * (half - 0.5))) inside++;
                if (!roads.Contains(cx + nx * (half + 0.5), cz + nz * (half + 0.5)) && !roads.Contains(cx - nx * (half + 0.5), cz - nz * (half + 0.5))) outside++;
            }
            Check(inside == 89, "points half a metre inside the corridor on both sides of the curve are kept clear: " + inside + " of 89");
            Check(outside == 89, "points half a metre outside the corridor are not: " + outside + " of 89");
            return 2;
        }

        private static async Task<int> TreesStayOffEveryRoad(TestPlace place, double budgetSeconds, bool water)
        {
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null) return 0;
            string name = place.Name;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            // Water needs terrain to carve into; the dense cities plan both so that trees also stay off the water.
            Layer[] ground = water ? new[] { Layer.Terrain, Layer.Water } : new[] { Layer.Water };
            ImportResult without = await ImportPlanner.PlanAsync(Request(place, catalogue, ground.Append(Layer.Trees).ToArray()), source, null, CancellationToken.None);
            var watch = Stopwatch.StartNew();
            ImportResult with = await ImportPlanner.PlanAsync(Request(place, catalogue, ground.Append(Layer.Roads).Append(Layer.Trees).ToArray()), source, null, CancellationToken.None);
            watch.Stop();
            RoadsPlan roads = with.Plan.Roads ?? throw new Exception(name + " has no roads plan: " + TreesPlaceTests.Reasons(with));
            TreesPlan trees = with.Plan.Trees ?? throw new Exception(name + " has no trees plan: " + TreesPlaceTests.Reasons(with));
            int before = without.Plan.Trees!.Count;

            // Independent check: sample every road curve every half metre and look for trees near a sample.
            var samples = new Dictionary<(int, int), List<(double X, double Z, double R)>>();
            const double cell = 32;
            Dictionary<string, double> widths = catalogue.Types.ToDictionary(t => t.PrefabId, t => t.WidthMeters);
            foreach (RoadSubmission s in roads.Submissions)
            {
                double r = widths[s.PrefabId] / 2 + NetworkCorridors.ClearanceMetres - 0.3;
                double length = Dist(s.Start, s.Control1) + Dist(s.Control1, s.Control2) + Dist(s.Control2, s.End);
                int n = Math.Max(1, (int)Math.Ceiling(length / 0.5));
                for (int i = 0; i <= n; i++)
                {
                    double t = i / (double)n, u = 1 - t;
                    double x = u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X;
                    double z = u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z;
                    var key = ((int)Math.Floor(x / cell), (int)Math.Floor(z / cell));
                    if (!samples.TryGetValue(key, out var list)) samples[key] = list = new List<(double, double, double)>();
                    list.Add((x, z, r));
                }
            }
            int onRoads = 0;
            for (int i = 0; i < trees.Count; i++)
            {
                double x = trees.X(i), z = trees.Z(i);
                int cx = (int)Math.Floor(x / cell), cz = (int)Math.Floor(z / cell);
                bool hit = false;
                for (int dx = -1; dx <= 1 && !hit; dx++)
                    for (int dz = -1; dz <= 1 && !hit; dz++)
                        if (samples.TryGetValue((cx + dx, cz + dz), out var list))
                            foreach (var p in list)
                                if ((p.X - x) * (p.X - x) + (p.Z - z) * (p.Z - z) < p.R * p.R) { hit = true; break; }
                if (hit) onRoads++;
            }
            LayerReport report = with.Report.Layers.Single(l => l.Layer == Layer.Trees);
            ReportEntry? kept = report.Entries.SingleOrDefault(e => e.Feature == "Tree spots on roads");
            Console.WriteLine("  " + name + " at Streets, Medium trees: " + before + " without roads, " + trees.Count + " with " + roads.Submissions.Count
                + " road submissions (" + (kept?.Count ?? 0) + " spots on roads); planned in " + watch.Elapsed.TotalSeconds.ToString("0.0") + " s");
            Check(onRoads == 0, "no " + name + " tree lies inside a road corridor: " + onRoads + " do");
            // Only scattered spots share this count. Mapped features have separate outcomes, and
            // losing a mapped tree can let nearby scattered spots return.
            int Spots(ImportResult result, string feature) => result.Report.Layers.Single(l => l.Layer == Layer.Trees)
                .Entries.SingleOrDefault(e => e.Feature == feature)?.Count ?? 0;
            int ScatteredSpotsOutsideRoads(ImportResult result)
            {
                TreesPlan plan = result.Plan.Trees!;
                plan.CountByOrigin().TryGetValue(TreeOrigin.Mapped, out int mapped);
                return plan.Count - mapped
                    + Spots(result, "Tree spots on water")
                    + Spots(result, "Scattered trees near mapped trees")
                    + Spots(result, "Trees over the density cap");
            }

            int givenBack = Spots(without, "Tree spots on water") - Spots(with, "Tree spots on water");
            Check(givenBack >= 0, "no more tree spots fall on water with the roads: " + givenBack);
            int expectedRoadClearance = ScatteredSpotsOutsideRoads(without) - ScatteredSpotsOutsideRoads(with);
            Check(kept != null && kept.Outcome == Outcome.Skipped && kept.Count == expectedRoadClearance && kept.Count > 1000,
                "the report counts the scattered tree spots kept clear of roads: "
                + (kept?.Count ?? 0) + " reported, " + expectedRoadClearance + " expected");
            Check(watch.Elapsed.TotalSeconds < budgetSeconds, "planning " + name + " water, roads and trees at Streets takes under " + budgetSeconds + " s: " + watch.Elapsed.TotalSeconds.ToString("0.0") + " s");
            ReportEntry? onWater = report.Entries.SingleOrDefault(e => e.Feature == "Tree spots on water");
            Check(!water || (onWater != null && onWater.Count > 100), name + ": tree spots on the water are kept clear and counted: " + TreesPlaceTests.Reasons(with));

            if (place != TestPlaces.Davis) return 4;

            // The corridor index alone: build it for every Davis submission and test half a million points.
            var corridorWatch = Stopwatch.StartNew();
            KeepClear corridors = NetworkCorridors.Roads(roads, catalogue);
            var random = new Random(52);
            int hits = 0;
            for (int i = 0; i < 500000; i++)
                if (corridors.Contains(random.NextDouble() * 14336 - 7168, random.NextDouble() * 14336 - 7168)) hits++;
            corridorWatch.Stop();
            Console.WriteLine("  Davis road corridors: built and queried 500,000 points in " + corridorWatch.ElapsedMilliseconds + " ms (" + hits + " inside)");
            Check(corridorWatch.Elapsed.TotalSeconds < 2, "the road corridors answer half a million points within two seconds: " + corridorWatch.ElapsedMilliseconds + " ms");
            return 4 + 1;
        }

        private static async Task<int> WithoutTheRoadsLayerTreesArePlantedWithoutRoadExclusion()
        {
            TestPlace place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            ImportResult unchecked_ = await ImportPlanner.PlanAsync(Request(place, catalogue, Layer.Water, Layer.Trees), recorded, null, CancellationToken.None);
            // OpenStreetMap alone, so its failure is not covered by the map tiles.
            ImportRequest failing = Request(place, catalogue, Layer.Water, Layer.Roads, Layer.Trees);
            failing.ForceRoadSource = RoadSource.OpenStreetMap;
            ImportResult failed = await ImportPlanner.PlanAsync(failing, new FailingSource(recorded, "osm-transport"), null, CancellationToken.None);

            Check(failed.Plan.Roads == null && failed.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries.Any(e => e.Outcome == Outcome.Skipped),
                "the Roads Layer failed and says so: " + TreesPlaceTests.Reasons(failed));
            foreach (ImportResult result in new[] { unchecked_, failed })
            {
                LayerReport trees = result.Report.Layers.Single(l => l.Layer == Layer.Trees);
                Check(!trees.Entries.Any(e => e.Feature.IndexOf("road", StringComparison.OrdinalIgnoreCase) >= 0 || e.Reason.IndexOf("road", StringComparison.OrdinalIgnoreCase) >= 0),
                    "the Trees report says nothing about roads: " + TreesPlaceTests.Reasons(result));
            }
            Check(failed.Plan.Trees != null && failed.Plan.Trees.Count == unchecked_.Plan.Trees!.Count,
                "trees are planted as without roads: " + failed.Plan.Trees?.Count + " against " + unchecked_.Plan.Trees!.Count);
            return 4;
        }

        private static ImportRequest Request(TestPlace place, RoadCatalogue catalogue, params Layer[] layers) =>
            new ImportRequest(place.Latitude, place.Longitude, layers, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = DetailLevel.Streets,
                TreeDensity = TreeDensity.Medium
            };

        private static RoadSubmission Straight(string prefab, double x0, double z0, double x1, double z1) =>
            new RoadSubmission("road", "test:1", "test:1:0", prefab, "a", "b", new RoadPoint(x0, z0),
                new RoadPoint(x0 + (x1 - x0) / 3, z0 + (z1 - z0) / 3), new RoadPoint(x0 + 2 * (x1 - x0) / 3, z0 + 2 * (z1 - z0) / 3), new RoadPoint(x1, z1));

        private static double Dist(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private sealed class FailingSource : ISourceData
        {
            private readonly ISourceData _inner;
            private readonly string _dataset;

            public FailingSource(ISourceData inner, string dataset) { _inner = inner; _dataset = dataset; }

            public Task<SourceResponse> FetchAsync(Providers.Networking.DownloadRequestSpec request, CancellationToken token) =>
                request.Identity.Provider.DatasetId.Value == _dataset ? Task.FromResult(SourceResponse.Failed(null, "network unreachable")) : _inner.FetchAsync(request, token);
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
