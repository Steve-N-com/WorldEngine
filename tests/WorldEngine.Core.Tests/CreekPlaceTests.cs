using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Named creeks hold water (ticket #77). The owner's Yosemite Import showed Mirror Lake without Tenaya
    /// Creek: every waterway=stream was carved as a dry channel. Now named streams of a meaningful
    /// length, and streams that join two water areas, get a levelled channel with water sources
    /// that follows the valley floor the terrain already has; unnamed trickles stay dry.
    /// </summary>
    internal static class CreekPlaceTests
    {
        private static int _checks;

        public static async Task<int> Run()
        {
            _checks = 0;
            // Measured 2026-12-03: Taeschbach 663 m over 2639 m and Makawea Stream 671 m over 1545 m flooded;
            // Kamanaiki Stream (400 m over 4493 m) and Zmuttbach (603 m over 7037 m) hold their water.
            Check(WorldEngine.Core.Water.InlandWater.SteepAsATorrent(663, 2639) && WorldEngine.Core.Water.InlandWater.SteepAsATorrent(671, 1545), "a stream falling a quarter of its length is a torrent");
            Check(!WorldEngine.Core.Water.InlandWater.SteepAsATorrent(400, 4493) && !WorldEngine.Core.Water.InlandWater.SteepAsATorrent(603, 7037), "a valley stream is not a torrent");
            Check(!WorldEngine.Core.Water.InlandWater.SteepAsATorrent(60, 200), "a short steep step is not a torrent");
            await TenayaCreekHoldsWaterDownTheValley();
            await UnnamedTricklesStayDry();
            await CountCreeksAndDryChannels();
            Console.WriteLine("Creek place tests: PASS (" + _checks + " checks)");
            return _checks;
        }

        private static async Task TenayaCreekHoldsWaterDownTheValley()
        {
            TestPlace place = TestPlaces.Yosemite;
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null) return;
            ImportResult withWater = await Plan(place, source, Layer.Terrain, Layer.Water);
            ImportResult terrainOnly = await Plan(place, source, Layer.Terrain);
            WaterPlan water = withWater.Plan.Water ?? throw new Exception("Yosemite water plan is missing");
            TerrainPlan carved = withWater.Plan.Terrain ?? throw new Exception("Yosemite terrain plan is missing");
            TerrainPlan ground = terrainOnly.Plan.Terrain ?? throw new Exception("Yosemite terrain-only plan is missing");

            List<WaterBody> tenaya = water.Bodies.Where(b => b.Feature == "Stream Tenaya Creek").ToList();
            Check(tenaya.Count > 0 && tenaya.All(b => b.Kind == WaterBodyKind.River),
                "Tenaya Creek is planned as water: " + string.Join(", ", water.Bodies.Select(b => b.Feature).Distinct()));
            Check(tenaya.Sum(b => b.Sources.Count) >= 3, "Tenaya Creek has water sources along it: " + tenaya.Sum(b => b.Sources.Count));
            LayerReport report = withWater.Report.Layers.Single(l => l.Layer == Layer.Water);
            ReportEntry entry = report.Entries.First(e => e.Feature == "Stream Tenaya Creek");
            Check(entry.Outcome != Outcome.Skipped && entry.Reason.IndexOf("dry channel", StringComparison.Ordinal) < 0,
                "Tenaya Creek is not reported as a dry channel: " + entry.Reason);

            // It runs into Mirror Lake (Lake at 37.7486, -119.5494) and on below it.
            MapCoordinateContext context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
            WaterBody mirror = water.Bodies.Single(b => b.Kind == WaterBodyKind.Lake && b.Feature.StartsWith("Lake at 37.748", StringComparison.Ordinal));
            List<CoursePoint> course = tenaya.SelectMany(b => b.Course).ToList();
            double nearLake = course.Min(p => mirror.CheckPoints.Min(q => Math.Sqrt(Sq(p.X - q.X) + Sq(p.Z - q.Z))));
            Check(nearLake < 30, "Tenaya Creek reaches Mirror Lake: nearest course point " + nearLake.ToString("0", CultureInfo.InvariantCulture) + " m from its water");
            Cs2HorizontalCoordinate above = context.RealToCS2(new Wgs84Coordinate(37.7559, -119.5404)); // Tenaya Canyon, 1 km upstream of the lake
            Check(course.Any(p => Math.Sqrt(Sq(p.X - above.X) + Sq(p.Z - above.Z)) < 400 && water.SeedDepthAt(p.X, p.Z) > 1),
                "Tenaya Creek holds planned water in the canyon above Mirror Lake");

            // Planned water along its whole course, at the channel centre.
            int points = 0, wet = 0;
            foreach (WaterBody body in tenaya)
                foreach (CoursePoint p in body.Course)
                {
                    points++;
                    if (water.SeedDepthAt(p.X, p.Z) >= 1) wet++;
                }
            Check(wet >= points * 0.9, "Tenaya Creek is planned at least 1 m deep at " + wet + " of " + points + " centre points");

            // Valley floor: the water surface does not sit above the ground the terrain already had
            // (no channel perched on raised banks across the valley), and the water stays in the channel.
            double lift = Lift(carved, ground);
            int perched = 0;
            foreach (CoursePoint p in course)
                if (p.SurfaceMetres > TerrainAt(ground, p.X, p.Z) + lift + 1.0) perched++;
            Check(perched <= course.Count / 20, "Tenaya Creek's surface lies on the valley floor: above the unchanged ground at " + perched + " of " + course.Count + " points");
            int spread = tenaya.Sum(b => b.CheckPoints.Count(q => course.Min(p => Sq(p.X - q.X) + Sq(p.Z - q.Z)) > Sq(45)));
            Check(spread <= tenaya.Sum(b => b.CheckPoints.Count) / 20, "Tenaya Creek's water stays within 45 m of its course: " + spread + " check points further out");

            // The end-of-Import water check reads it: its own check points, dry points beside it
            // to see a flood, and centre probes along the course.
            Check(tenaya.All(b => b.CheckPoints.Count > 0) && tenaya.Sum(b => b.OutsidePoints.Count) >= 20,
                "the water check reads Tenaya Creek and the ground beside it: " + tenaya.Sum(b => b.OutsidePoints.Count) + " outside points");
            IReadOnlyList<WaterCentreProbe> probes = WaterCoverage.CentreProbes(water);
            Check(probes.Count(p => p.Feature == "Stream Tenaya Creek") >= 10, "the water check probes Tenaya Creek's centre line");
            Check(water.Bodies.Where(b => b.Kind == WaterBodyKind.River).Select(b => b.Feature).Distinct().All(f => probes.Any(p => p.Feature == f)),
                "every river and creek is probed at its centre line");
            float[] dryAbove = probes.Select(p => p.Feature == "Stream Tenaya Creek" ? 0f : (float)p.PlannedDepthMetres).ToArray();
            IReadOnlyList<string> lines = WaterCoverage.DescribeCentres(probes, dryAbove);
            string tenayaLine = lines.Single(l => l.StartsWith("centre of Stream Tenaya Creek:", StringComparison.Ordinal));
            Check(tenayaLine.Contains(": 0 of ") && lines.Where(l => l != tenayaLine).All(l => !l.Contains(": 0 of ")),
                "the centre line log says which creek holds no water: " + tenayaLine);
        }

        private static async Task UnnamedTricklesStayDry()
        {
            foreach (TestPlace place in new[] { TestPlaces.Yosemite, TestPlaces.Innsbruck })
            {
                ISourceData? source = TestPlaces.OpenRecording(place);
                if (source == null) continue;
                ImportResult result = await Plan(place, source, Layer.Terrain, Layer.Water);
                WaterPlan water = result.Plan.Water ?? throw new Exception(place.Name + " water plan is missing");
                LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Water);
                Check(report.Entries.Any(e => e.Feature.StartsWith("Stream", StringComparison.Ordinal) && e.Outcome == Outcome.Approximated
                    && e.Reason.IndexOf("dry channel", StringComparison.Ordinal) >= 0), place.Name + ": small streams are still dry channels");
                Check(water.Bodies.All(b => !b.Feature.StartsWith("Stream at", StringComparison.Ordinal) && !b.Feature.StartsWith("Streams without", StringComparison.Ordinal)),
                    place.Name + ": unnamed streams that join no water get no water");
            }
        }

        /// <summary>Prints water creeks and dry channels per place, for the ticket report.</summary>
        private static async Task CountCreeksAndDryChannels()
        {
            foreach (TestPlace place in new[] { TestPlaces.Yosemite, TestPlaces.Davis, TestPlaces.Innsbruck })
            {
                ISourceData? source = TestPlaces.OpenRecording(place);
                if (source == null) continue;
                ImportResult result = await Plan(place, source, Layer.Terrain, Layer.Water);
                WaterPlan water = result.Plan.Water!;
                LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Water);
                List<string> creeks = water.Bodies.Where(b => b.Feature.StartsWith("Stream", StringComparison.Ordinal)).Select(b => b.Feature).Distinct().ToList();
                int dry = report.Entries.Where(e => e.Feature.StartsWith("Stream", StringComparison.Ordinal) && e.Reason.IndexOf("dry channel", StringComparison.Ordinal) >= 0).Sum(e => e.Count);
                Console.WriteLine("  " + place.Name + ": " + creeks.Count + " creeks with water (" + string.Join(", ", creeks) + "), " + dry + " streams as dry channels");
                _checks++;
            }
        }

        private static Task<ImportResult> Plan(TestPlace place, ISourceData source, params Layer[] layers) =>
            ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, layers, place.MapSizeMetres), source, null, CancellationToken.None);

        /// <summary>The constant height difference between two plans of one place (each plan has its own vertical lift).</summary>
        private static double Lift(TerrainPlan a, TerrainPlan b)
        {
            var differences = new List<double>();
            int step = Math.Max(1, a.Resolution / 64);
            for (int r = 0; r < a.Resolution; r += step)
                for (int c = 0; c < a.Resolution; c += step)
                    differences.Add(a.HeightMetres(r, c) - b.HeightMetres(r, c));
            differences.Sort();
            return differences[differences.Count / 2];
        }

        private static double TerrainAt(TerrainPlan terrain, double x, double z)
        {
            double half = terrain.GridSpacingMetres * (terrain.Resolution - 1) / 2d;
            int column = Math.Max(0, Math.Min(terrain.Resolution - 1, (int)Math.Round((x + half) / terrain.GridSpacingMetres)));
            int row = Math.Max(0, Math.Min(terrain.Resolution - 1, (int)Math.Round((half - z) / terrain.GridSpacingMetres)));
            return terrain.HeightMetres(row, column);
        }

        private static double Sq(double v) => v * v;

        private static void Check(bool condition, string what)
        {
            _checks++;
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
