using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.National;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Tests
{
    internal static class NationalLidarTests
    {
        internal static readonly TestPlace Tokyo = new TestPlace("tokyo-lidar", 35.6979, 139.7041, 8192d, Layer.Terrain);
        // Recorded with the water too, for the canals and lakes over AHN gaps; the other checks plan the terrain alone.
        internal static readonly TestPlace Rotterdam = new TestPlace("rotterdam-lidar", 51.9225, 4.4792, 8192d, Layer.Terrain, Layer.Water);
        private static readonly TestPlace[] Places = { Tokyo, Rotterdam };
        private static readonly TestPlace Brecon = new TestPlace("brecon-lidar-gap", 51.884, -3.439, 2048d, Layer.Terrain);
        // The two-point differences were measured independently from the providers' numeric rasters.
        private static readonly (TestPlace Place, string Source, string Credit, double Latitude, double Longitude, double Relief)[] RegionalPlaces =
        {
            (new TestPlace("velizy-lidar", 48.7556, 2.2503, 2048d, Layer.Terrain),
                "IGN LiDAR HD MNT", "Institut national de l'information géographique et forestière", 48.7591931, 2.2503, -4.04),
            (new TestPlace("shropshire-lidar", 52.6352, -2.2943, 2048d, Layer.Terrain),
                "Environment Agency 1 m DTM", "Environment Agency copyright and/or database right 2025", 52.6396913, -2.2943, -15.12),
            (new TestPlace("madrid-lidar", 40.405, -3.705, 2048d, Layer.Terrain),
                "IGN MDT05", "Obra derivada de MDT05-cob1 2008-2015 CC-BY 4.0 scne.es", 40.4094914, -3.705, 35.0),
            (new TestPlace("oslo-lidar", 59.9135, 10.7394, 2048d, Layer.Terrain),
                "Kartverket DTM", "©Kartverket", 59.9179913, 10.7394, 8.2),
            (new TestPlace("dortmund-lidar", 51.5136, 7.4653, 2048d, Layer.Terrain),
                "Geobasis NRW DGM1", "Geobasis NRW / Bezirksregierung Köln", 51.5171931, 7.4710739, -5.58)
        };

        public static async Task<int> Record(string name)
        {
            TestPlace place = Places.Concat(RegionalPlaces.Select(fixture => fixture.Place)).Append(Brecon).Single(p => p.Name == name);
            using var source = new DownloadedSourceData(TestPlaces.RecordingFolder(place), Console.WriteLine) { RefreshOldAnswers = false };
            foreach (bool preferLidar in new[] { false, true })
            {
                ImportResult result = await Plan(place, source, preferLidar, place.RecordedLayers);
                Console.WriteLine(result.Report.ToText());
                string expected = preferLidar && place != Brecon ? SourceName(place) : "Copernicus GLO-30";
                if (result.Plan.Terrain?.Source.StartsWith(expected, StringComparison.Ordinal) != true) return 1;
                if (preferLidar && place == Brecon && !ReportsNoCoverage(result)) return 1;
            }
            return 0;
        }

        public static async Task<int> Run()
        {
            int checks = 0;
            foreach (TestPlace place in Places)
            {
                ISourceData? recorded = TestPlaces.OpenRecording(place);
                if (recorded == null) continue;

                TerrainPlan global = await VerifyOutage(place, recorded, usesNationalByDefault: true);
                ImportResult withLidar = await Plan(place, recorded);
                TerrainPlan terrain = withLidar.Plan.Terrain ?? throw new InvalidOperationException(withLidar.Report.ToText());
                string report = withLidar.Report.ToText();
                string credit = place == Tokyo ? "Geospatial Information Authority of Japan" : "AHN / Rijkswaterstaat via PDOK";
                Check(terrain.Source.StartsWith(SourceName(place), StringComparison.Ordinal) && report.Contains(credit),
                    "the default terrain identifies and credits its national source: " + report);
                // Differences cancel the game's inland lift. The source heights from Pillow
                // are Tokyo 31.43 to 33.76 m, and Rotterdam +0.46 to -1.51 m.
                var (latitude, longitude, expectedDifference) = place == Tokyo
                    ? (35.696, 139.682, 2.33) : (51.93, 4.455, -1.97);
                double relief = HeightDifference(terrain, place, latitude, longitude);
                Check(Math.Abs(relief - expectedDifference) < 0.4
                    && Math.Abs(HeightDifference(global, place, latitude, longitude) - relief) > 1.5,
                    "the planned relief matches the recorded bare-earth heights within 0.4 m: " + relief);
                Check(report.Contains("playable height samples") && report.Contains("Copernicus GLO-30 fallback"),
                    "areas missing national coverage use the global terrain and are reported: " + report);
                int placeChecks = 5;

                if (place == Rotterdam)
                {
                    CheckRotterdamSeams(terrain, global);
                    placeChecks += 1 + await CheckRotterdamGaps(recorded, terrain, global, report);
                }

                if (place == Tokyo)
                {
                    // The central GSI tile is missing, but the other tile downloads are intact.
                    ImportResult gap = await Plan(place, new NationalOutage(recorded, "15/29100/12901"), true);
                    TerrainPlan mixed = gap.Plan.Terrain ?? throw new InvalidOperationException(gap.Report.ToText());
                    Check(Math.Abs(HeightDifference(mixed, Tokyo, 35.6979, 139.7065)
                        - HeightDifference(global, Tokyo, 35.6979, 139.7065)) < 0.12
                        && Math.Abs(mixed.HeightMetres(terrain.Resolution / 2, 512) - terrain.HeightMetres(terrain.Resolution / 2, 512)) < 0.12
                        && gap.Report.ToText().Contains("1 GSI tile outside DEM5A coverage"),
                        "a missing tile uses global relief within it and keeps national heights beyond its boundary");
                    placeChecks++;
                }

                Console.WriteLine(report);
                Console.WriteLine(FormattableString.Invariant($"{place.Name} fitted centre: Copernicus {Centre(global):0.00} m, national {Centre(terrain):0.00} m"));
                checks += PlaceSuites.Ran(TestPlaces.SuiteName(place), placeChecks);
            }
            foreach (var fixture in RegionalPlaces)
            {
                TestPlace place = fixture.Place;
                ISourceData? recorded = TestPlaces.OpenRecording(place);
                if (recorded == null) continue;

                TerrainPlan global = await VerifyOutage(place, recorded, usesNationalByDefault: false);
                ImportResult withLidar = await Plan(place, recorded, true);
                string report = withLidar.Report.ToText();
                TerrainPlan terrain = withLidar.Plan.Terrain ?? throw new InvalidOperationException(report);
                Check(terrain.Source.StartsWith(fixture.Source, StringComparison.Ordinal) && report.Contains(fixture.Credit),
                    "the imported terrain identifies and credits its national source: " + report);
                double relief = HeightDifference(terrain, place, fixture.Latitude, fixture.Longitude);
                Check(Math.Abs(relief - fixture.Relief) < 1.5 && !terrain.HeightsR16.SequenceEqual(global.HeightsR16),
                    "the fitted relief matches the recorded bare-earth relief: " + relief);
                int placeChecks = 4;
                if (place.Name == "oslo-lidar")
                {
                    Check(report.Contains("playable height samples") && report.Contains("Copernicus GLO-30 fallback"),
                        "the shoreline gaps use the global terrain and are reported: " + report);
                    placeChecks++;
                }
                Console.WriteLine(report);
                checks += PlaceSuites.Ran(TestPlaces.SuiteName(place), placeChecks);
            }
            ISourceData? noCoverage = TestPlaces.OpenRecording(Brecon);
            if (noCoverage != null)
            {
                ImportResult baseline = await Plan(Brecon, noCoverage, false);
                ImportResult gap = await Plan(Brecon, noCoverage, true);
                Check(baseline.Plan.Terrain?.Source == "Copernicus GLO-30"
                    && gap.Plan.Terrain?.Source == baseline.Plan.Terrain.Source
                    && gap.Plan.Terrain.HeightsR16.SequenceEqual(baseline.Plan.Terrain.HeightsR16)
                    && ReportsNoCoverage(gap),
                    "an entirely uncovered map uses the default global heights and reports the coverage gap: " + gap.Report.ToText());
                checks += PlaceSuites.Ran(TestPlaces.SuiteName(Brecon), 1);
            }
            return checks;
        }

        private static void CheckRotterdamSeams(TerrainPlan terrain, TerrainPlan global)
        {
            // Adjacent samples across four AHN coverage edges in the Rotterdam recording.
            // The baseline abrupt join adds 7 to 16 m to these otherwise gradual fallback slopes.
            var boundary = new[] { (1661, 3523, 1, 0), (2374, 1541, 1, 0), (1463, 2658, 0, 1), (2536, 1159, 0, 1) };
            foreach (var (row, col, dr, dc) in boundary)
            {
                double jump = terrain.HeightMetres(row + dr, col + dc) - terrain.HeightMetres(row, col);
                double fallbackSlope = global.HeightMetres(row + dr, col + dc) - global.HeightMetres(row, col);
                Check(Math.Abs(jump) <= Math.Abs(fallbackSlope) + 0.13,
                    FormattableString.Invariant($"the Rotterdam coverage edge at ({row}, {col}) adds at most two height increments to the local slope, got a {jump:0.00} m step"));
            }
        }

        /// <summary>
        /// The AHN DTM has no ground under buildings and water. Its gaps are filled without touching the
        /// AHN samples, without domes over buildings, and without lifting canals and lakes to the quays.
        /// </summary>
        private static async Task<int> CheckRotterdamGaps(ISourceData recorded, TerrainPlan terrain, TerrainPlan global, string report)
        {
            int n = terrain.Resolution;
            var context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(Rotterdam.Latitude, Rotterdam.Longitude), Rotterdam.MapSizeMetres);
            var (raster, _) = await NationalTerrain.ReadAsync(NationalTerrain.Ahn, context, recorded, null, CancellationToken.None);
            var (ahn, _, _, _) = new TerrainSampler().ReadSamples(context, raster, n, n, TerrainResamplingKernel.Bilinear, CancellationToken.None);

            // The fill itself leaves every AHN sample bit for bit as it was.
            var globalHeights = new float[n * n];
            for (int row = 0; row < n; row++)
                for (int col = 0; col < n; col++) globalHeights[row * n + col] = global.HeightMetres(row, col);
            float[] filled = (float[])ahn.Clone();
            NationalTerrain.FillAhnGaps(filled, new TerrainGrid(n, n, terrain.GridSpacingMetres, globalHeights), context.HorizontalScale, null, CancellationToken.None);
            int changed = 0, missing = 0;
            for (int i = 0; i < ahn.Length; i++)
            {
                if (float.IsNaN(filled[i]) || float.IsInfinity(filled[i])) missing++;
                if (!float.IsNaN(ahn[i]) && BitConverter.SingleToInt32Bits(ahn[i]) != BitConverter.SingleToInt32Bits(filled[i])) changed++;
            }
            Check(changed == 0 && missing == 0, FormattableString.Invariant($"the AHN gap fill keeps every AHN sample and fills every gap: {changed} changed, {missing} unfilled"));

            // The plan holds every AHN sample to within the game's 16-bit height step.
            double shift = Shift(terrain, ahn), step = terrain.HeightScaleMetres / ushort.MaxValue, worst = 0;
            for (int row = 0; row < n; row++)
                for (int col = 0; col < n; col++)
                {
                    float a = ahn[row * n + col];
                    if (!float.IsNaN(a)) worst = Math.Max(worst, Math.Abs(terrain.HeightMetres(row, col) - a - shift));
                }
            Check(worst <= step / 2 + 0.001, FormattableString.Invariant($"the planned terrain keeps the AHN samples to the 16-bit height step: off by up to {worst:0.000} m"));

            // No dome over an enclosed gap: nothing in it stands more than 1 m above the AHN ground around it.
            byte[] kinds = NationalTerrain.ClassifyAhnGaps((float[])ahn.Clone(), n, terrain.GridSpacingMetres / context.HorizontalScale, out _, CancellationToken.None);
            var seen = new bool[kinds.Length];
            var stack = new Stack<int>();
            int gaps = 0, domes = 0;
            double highest = double.NegativeInfinity;
            (int Row, int Col) at = (0, 0);
            for (int start = 0; start < kinds.Length; start++)
            {
                if (kinds[start] != NationalTerrain.EnclosedGap || seen[start]) continue;
                gaps++;
                double top = double.NegativeInfinity, ring = double.NegativeInfinity;
                seen[start] = true;
                stack.Push(start);
                while (stack.Count > 0)
                {
                    int c = stack.Pop(), r = c / n, k = c % n;
                    top = Math.Max(top, terrain.HeightMetres(r, k));
                    foreach (int q in new[] { k > 0 ? c - 1 : -1, k < n - 1 ? c + 1 : -1, r > 0 ? c - n : -1, r < n - 1 ? c + n : -1 })
                    {
                        if (q < 0) continue;
                        if (kinds[q] == NationalTerrain.MeasuredSample) ring = Math.Max(ring, terrain.HeightMetres(q / n, q % n));
                        else if (!seen[q]) { seen[q] = true; stack.Push(q); }
                    }
                }
                if (top - ring > 1) domes++;
                if (top - ring > highest) { highest = top - ring; at = (start / n, start % n); }
            }
            Check(gaps > 20000 && domes == 0, FormattableString.Invariant(
                $"no enclosed AHN gap rises more than 1 m above the AHN ground around it: {domes} of {gaps} do, the highest {highest:0.00} m at ({at.Row}, {at.Col})"));
            Check(report.Contains("interpolated as bare ground from the AHN heights around them") && report.Contains("shifted to meet the AHN NAP heights"),
                "the Import report says how the AHN gaps were filled: " + report);

            // With the water Layer, canals and lakes over AHN gaps stay below the AHN quays around them.
            ImportResult wet = await Plan(Rotterdam, recorded, null, new[] { Layer.Terrain, Layer.Water });
            TerrainPlan wetTerrain = wet.Plan.Terrain ?? throw new InvalidOperationException(wet.Report.ToText());
            WaterPlan water = wet.Plan.Water ?? throw new InvalidOperationException(wet.Report.ToText());
            double wetShift = Shift(wetTerrain, ahn);
            int bodies = 0, atQuay = 0;
            var raised = new List<string>();
            foreach (WaterBody body in water.Bodies)
            {
                double shore = ShoreHeight(body.SeedCells, water, ahn, n, wetTerrain.GridSpacingMetres);
                if (double.IsNaN(shore)) continue;
                bodies++;
                double surface = (body.Course.Count > 0 ? body.Course.Average(p => p.SurfaceMetres) : body.SurfaceMetres) - wetShift;
                if (surface < shore - 0.25) continue;
                atQuay++;
                raised.Add(FormattableString.Invariant($"{body.Feature} {surface:0.00} m (shore {shore:0.00} m)"));
            }
            Check(bodies > 100 && atQuay <= bodies / 20 && wet.Report.ToText().Contains("gap samples under mapped water at the Copernicus GLO-30 water level"),
                FormattableString.Invariant($"canals and lakes over AHN gaps lie below the AHN ground along their shores: {atQuay} of {bodies} at or above it: ") + string.Join(", ", raised));
            return 5;
        }

        /// <summary>The planned height minus the AHN height at the AHN samples (the vertical fit's lift).</summary>
        private static double Shift(TerrainPlan terrain, float[] ahn)
        {
            int n = terrain.Resolution;
            var differences = new List<double>();
            for (int row = 0; row < n; row += 5)
                for (int col = 0; col < n; col += 5)
                {
                    float a = ahn[row * n + col];
                    if (!float.IsNaN(a)) differences.Add(terrain.HeightMetres(row, col) - a);
                }
            differences.Sort();
            return differences[differences.Count / 2];
        }

        /// <summary>The median AHN height of the AHN samples within 12 m outside a water body's cells; NaN when there are too few.</summary>
        private static double ShoreHeight(IReadOnlyList<int> cells, WaterPlan water, float[] ahn, int n, double spacing)
        {
            const int margin = 6;
            if (cells.Count == 0) return double.NaN;
            int w = water.Resolution;
            double cellMetres = water.MapSizeMetres / w;
            var set = new HashSet<int>(cells);
            int r0 = Math.Max(0, (int)(cells.Min(c => c / w) * cellMetres / spacing) - margin);
            int r1 = Math.Min(n - 1, (int)((cells.Max(c => c / w) + 1) * cellMetres / spacing) + margin);
            int c0 = Math.Max(0, (int)(cells.Min(c => c % w) * cellMetres / spacing) - margin);
            int c1 = Math.Min(n - 1, (int)((cells.Max(c => c % w) + 1) * cellMetres / spacing) + margin);
            int height = r1 - r0 + 1, width = c1 - c0 + 1;
            var inBody = new bool[height * width];
            for (int r = 0; r < height; r++)
                for (int c = 0; c < width; c++)
                {
                    int cr = Math.Min(w - 1, (int)((r0 + r) * spacing / cellMetres)), cc = Math.Min(w - 1, (int)((c0 + c) * spacing / cellMetres));
                    inBody[r * width + c] = set.Contains(cr * w + cc);
                }
            bool[] near = inBody;
            for (int step = 0; step < margin; step++)
            {
                var grown = (bool[])near.Clone();
                for (int r = 0; r < height; r++)
                    for (int c = 0; c < width; c++)
                    {
                        if (!near[r * width + c]) continue;
                        if (r > 0) grown[(r - 1) * width + c] = true;
                        if (r < height - 1) grown[(r + 1) * width + c] = true;
                        if (c > 0) grown[r * width + c - 1] = true;
                        if (c < width - 1) grown[r * width + c + 1] = true;
                    }
                near = grown;
            }
            var shore = new List<float>();
            for (int r = 0; r < height; r++)
                for (int c = 0; c < width; c++)
                {
                    float a = ahn[(r0 + r) * n + c0 + c];
                    if (near[r * width + c] && !inBody[r * width + c] && !float.IsNaN(a)) shore.Add(a);
                }
            if (shore.Count < 20) return double.NaN;
            shore.Sort();
            return shore[shore.Count / 2];
        }

        private static bool ReportsNoCoverage(ImportResult result)
        {
            string report = result.Report.ToText();
            return report.Contains("Environment Agency 1 m DTM has no elevation coverage on this map")
                && report.Contains("Copernicus GLO-30 fallback");
        }

        private static async Task<TerrainPlan> VerifyOutage(TestPlace place, ISourceData recorded, bool usesNationalByDefault)
        {
            ImportResult baseline = await Plan(place, recorded, usesNationalByDefault ? false : null);
            ImportResult outage = await Plan(place, new NationalOutage(recorded), usesNationalByDefault ? null : true);
            Check(baseline.Plan.Terrain?.Source == "Copernicus GLO-30"
                && outage.Plan.Terrain?.Source == baseline.Plan.Terrain.Source
                && outage.Plan.Terrain.HeightOffsetMetres == baseline.Plan.Terrain.HeightOffsetMetres
                && outage.Plan.Terrain.HeightScaleMetres == baseline.Plan.Terrain.HeightScaleMetres
                && outage.Plan.Terrain.HeightsR16.SequenceEqual(baseline.Plan.Terrain.HeightsR16),
                "a national download failure uses the same global terrain as opting out of national lidar");
            Check(outage.Report.ToText().Contains("national source offline"),
                "the Import report names the national download failure: " + outage.Report.ToText());
            return baseline.Plan.Terrain!;
        }

        private static string SourceName(TestPlace place)
        {
            if (place == Tokyo) return "GSI DEM5A";
            if (place == Rotterdam) return "PDOK AHN DTM";
            return RegionalPlaces.Single(fixture => fixture.Place == place).Source;
        }

        private static double Centre(TerrainPlan terrain) => terrain.HeightAt(0, 0);

        private static double HeightDifference(TerrainPlan terrain, TestPlace place, double latitude, double longitude)
        {
            var context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
            var point = context.RealToCS2(new Wgs84Coordinate(latitude, longitude));
            return terrain.HeightAt(point.X, point.Z) - Centre(terrain);
        }

        private static Task<ImportResult> Plan(TestPlace place, ISourceData source, bool? preferLidar = null, Layer[]? layers = null)
        {
            var request = new ImportRequest(place.Latitude, place.Longitude, layers ?? new[] { Layer.Terrain }, place.MapSizeMetres);
            if (preferLidar.HasValue) request.PreferNationalLidar = preferLidar.Value;
            return ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
        }

        private static void Check(bool condition, string failure)
        {
            if (!condition) throw new InvalidOperationException("National lidar: " + failure);
        }

        private sealed class NationalOutage : ISourceData
        {
            private readonly ISourceData _recorded;
            private readonly string? _missingTile;
            public NationalOutage(ISourceData recorded, string? missingTile = null) { _recorded = recorded; _missingTile = missingTile; }

            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                if (_missingTile != null)
                    return request.Identity.StableResourceIdentity == _missingTile
                        ? Task.FromResult(SourceResponse.Failed(HttpStatusCode.NotFound, "tile has no coverage"))
                        : _recorded.FetchAsync(request, token);

                return request.Identity.Provider.AuthorityTier == ProviderAuthorityTier.NationalAuthoritative
                    ? Task.FromResult(SourceResponse.Failed(HttpStatusCode.ServiceUnavailable, "national source offline"))
                    : _recorded.FetchAsync(request, token);
            }
        }
    }
}
