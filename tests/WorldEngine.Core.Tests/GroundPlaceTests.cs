using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Ground;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The Ground Layer through the plan seam, on recorded places: the paint is planned per texel of
    /// the game's splatmap with soft edges; cropland is split into fields only along real
    /// boundaries (Mount Horeb's fields meet along its roads and lie every way, not along one invented slant); bare rock
    /// and steep slopes are left to the game's own rock (Yosemite's granite walls, Innsbruck above
    /// the tree line); water is never painted; every class is reported with its area; a failed
    /// download costs only its own source; and the read-back check counts paint the plan did not ask for.
    /// </summary>
    internal static class GroundPlaceTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += GroundIsAppliedAfterWaterAndBeforeRoads();
            checks += TheGamesReadBackIsANoteOfTheGroundLayer();
            checks += TheReadBackCheckCountsUnplannedPaint();
            checks += await DavisPaintFollowsTheLandWithSoftEdges();
            checks += await MountainPlacesGetTheAlpineSet();
            checks += await MountHorebFieldsFollowRealBoundaries();
            checks += await YosemiteGraniteIsLeftToTheGamesRock();
            checks += await YosemitePreviewPaintsMappedRockAndKeepsCliffsBare();
            checks += await RioPreviewPaintsMappedTidalFlatsAsSand();
            checks += await DavisPreviewKeepsTheSamePaint();
            checks += await InnsbruckRockAboveTheTreeLineIsLeftToTheGame();
            checks += await TheSameRequestGivesTheSamePaint();
            checks += await AFailedCoverDownloadLeavesOpenStreetMapPaint();
            Console.WriteLine("Ground place tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int GroundIsAppliedAfterWaterAndBeforeRoads()
        {
            List<Layer> order = ImportPlan.ApplyOrder.ToList();
            Check(order.Contains(Layer.Ground) && order.IndexOf(Layer.Water) < order.IndexOf(Layer.Ground) && order.IndexOf(Layer.Ground) < order.IndexOf(Layer.Roads),
                "ground paint goes on after the water and before any road or tree: " + string.Join(", ", order));
            return 1;
        }

        private static int TheGamesReadBackIsANoteOfTheGroundLayer()
        {
            var report = new ImportReport(new[]
            {
                new LayerReport(Layer.Ground, new[] { new ReportEntry(Outcome.Built, "Ground: sand and beaches", "painted", 7) }, new[] { "Sources: test" }),
                new LayerReport(Layer.Trees, new ReportEntry[0])
            });
            ImportReport after = report.WithNote(Layer.Ground, "Slot 4 read back: 7 of 7 cells painted");
            LayerReport ground = after.Layers.Single(l => l.Layer == Layer.Ground);
            Check(ground.Notes.SequenceEqual(new[] { "Sources: test", "Slot 4 read back: 7 of 7 cells painted" }) && ground.Built == 7
                && after.Layers.Single(l => l.Layer == Layer.Trees).Notes.Count == 0 && after.ToText().Contains("Slot 4 read back"),
                "the Mod's read-back lands in the Ground Layer's notes and the report text: " + after.ToText());
            return 1;
        }

        private static int TheReadBackCheckCountsUnplannedPaint()
        {
            // 4 x 4 texels, two bytes each: R = slot 1 | slot 2 << 4, G = slot 3 | slot 4 << 4.
            var planned = new byte[32];
            planned[0] = 0x0F;          // texel 0: slot 1 at 15
            planned[2] = 0x80;          // texel 1: slot 2 at 8
            planned[5] = 0x3A;          // texel 2: slot 3 at 10, slot 4 at 3
            byte[] same = (byte[])planned.Clone();
            IReadOnlyList<GroundPaintCheck.SlotResult> exact = GroundPaintCheck.Compare(planned, same, 4);
            Check(exact.Count == 4 && exact.All(r => r.Unplanned == 0 && r.Missing == 0 && r.Exact == r.Planned && GroundPaintCheck.NearZero(r))
                && exact[0].Planned == 1 && exact[1].Planned == 1 && exact[2].Planned == 1 && exact[3].Planned == 1,
                "an exact copy has no unplanned or missing paint: " + string.Join("; ", exact));

            byte[] spilled = (byte[])planned.Clone();
            spilled[0] = 0x0E;          // slot 1 weaker than planned: held, not exact
            spilled[6] = 0x05;          // texel 3: slot 1 where nothing was planned
            spilled[8] = 0x50;          // texel 4: slot 2 where nothing was planned
            spilled[5] = 0x30;          // texel 2: slot 3 lost
            IReadOnlyList<GroundPaintCheck.SlotResult> off = GroundPaintCheck.Compare(planned, spilled, 4);
            Check(off[0].Planned == 1 && off[0].Held == 1 && off[0].Exact == 0 && off[0].Unplanned == 1
                && off[1].Unplanned == 1 && off[1].Exact == 1 && off[2].Missing == 1 && off[2].Held == 0 && off[3].Exact == 1,
                "spilled, weakened and lost paint are each counted per slot: " + string.Join("; ", off));
            return 2;
        }

        private static async Task<int> DavisPaintFollowsTheLandWithSoftEdges()
        {
            TestPlace place = TestPlaces.Davis;
            ImportResult? result = await Plan(place, Layer.Terrain, Layer.Water, Layer.Roads, Layer.Ground);
            if (result == null) return 0;
            GroundPlan ground = result.Plan.Ground ?? throw new Exception("Davis has no ground plan: " + TreesPlaceTests.Reasons(result));
            MapCoordinateContext context = Context(place);
            int cells = ground.Resolution * ground.Resolution;

            Check(ground.Texels == 4096 && Math.Abs(ground.TexelMetres - place.MapSizeMetres / 4096) < 1e-9 && ground.CellMetres <= 7.01,
                "the paint is planned per splatmap texel (4096 across) from cells of at most 7 m: " + ground.Texels + " texels, cells of " + ground.CellMetres + " m");

            int farmland = Enum.GetValues(typeof(GroundClass)).Cast<GroundClass>().Where(GroundPaintTable.IsFarmland).Sum(k => ground.CellCount(k));
            Console.WriteLine("  davis ground: farmland " + farmland + " of " + cells + " cells in " + ground.FieldCount + " fields (ploughed " + ground.CellCount(GroundClass.FarmlandPloughed)
                + ", stubble " + ground.CellCount(GroundClass.FarmlandStubble) + ", green " + ground.CellCount(GroundClass.FarmlandGreen) + ", calm " + ground.CellCount(GroundClass.Cropland)
                + "); dry grass " + ground.CellCount(GroundClass.DryGrass) + ", forest floor " + ground.CellCount(GroundClass.ForestFloor) + ", wetland " + ground.CellCount(GroundClass.Wetland)
                + ", bare " + ground.CellCount(GroundClass.Bare) + ", sand " + ground.CellCount(GroundClass.Sand));
            Check(farmland > cells / 4, "Davis is ringed by cropland: " + farmland + " of " + cells + " cells are farmland");
            Check(ground.FieldCount > 100, "the cropland is cut into many fields along roads and mapped field edges: " + ground.FieldCount);
            Check(IsFarmland(ClassNear(ground, context, 38.5880, -121.8080)), "the fields north-west of Davis are farmland: " + ClassNear(ground, context, 38.5880, -121.8080));
            Check(!IsFarmland(ClassNear(ground, context, 38.5440, -121.7400)), "downtown Davis is not farmland: " + ClassNear(ground, context, 38.5440, -121.7400));

            // One look per field: a field never changes kind inside.
            var kinds = new Dictionary<int, GroundClass>();
            int mixed = 0;
            for (int r = 0; r < ground.Resolution; r++)
                for (int c = 0; c < ground.Resolution; c++)
                {
                    int field = ground.FieldAt(r, c);
                    if (field == 0) continue;
                    GroundClass kind = ground.ClassAt(r, c);
                    if (!kinds.TryGetValue(field, out GroundClass seen)) kinds[field] = kind;
                    else if (seen != kind) mixed++;
                }
            Check(mixed == 0 && kinds.Count == ground.FieldCount, "every field has one look: " + mixed + " cells differ from their field");

            // Soft edges: where paint meets unpainted ground, most steps between neighbouring texels are partial.
            int hard = 0, edges = 0;
            for (int slot = 1; slot <= GroundPlan.Slots; slot++)
                for (int y = 0; y < ground.Texels; y += 5)
                    for (int x = 0; x + 1 < ground.Texels; x++)
                    {
                        int a = ground.TexelWeight(slot, y, x), b = ground.TexelWeight(slot, y, x + 1);
                        if ((a == 0) == (b == 0)) continue;
                        edges++;
                        if (Math.Max(a, b) >= 10) hard++;
                    }
            Check(edges > 1000 && hard < edges / 5, "edges are anti-aliased, not cut texel to texel: " + hard + " hard steps in " + edges + " edges");

            // Davis has dry summers: most fields are harvested or ploughed, unlike Wisconsin's green ones.
            int fieldCells = ground.CellCount(GroundClass.FarmlandPloughed) + ground.CellCount(GroundClass.FarmlandStubble) + ground.CellCount(GroundClass.FarmlandGreen);
            double dryFields = (double)(ground.CellCount(GroundClass.FarmlandPloughed) + ground.CellCount(GroundClass.FarmlandStubble)) / fieldCells;
            Check(dryFields > 0.6, "Davis's fields are mostly stubble and ploughed earth in its dry summer: " + dryFields.ToString("P0"));

            // Forest floor belongs under woods, not under the street trees of the town: 1.6 km around downtown.
            Cs2HorizontalCoordinate downtown = context.RealToCS2(new Wgs84Coordinate(38.5440, -121.7400));
            int townTexels = 0, townForest = 0;
            for (double z = downtown.Z - 800; z <= downtown.Z + 800; z += ground.TexelMetres)
                for (double x = downtown.X - 800; x <= downtown.X + 800; x += ground.TexelMetres)
                {
                    townTexels++;
                    if (ground.TexelWeightAtPoint(GroundPaintTable.ForestFloorSlot, x, z) > 0) townForest++;
                }
            LayerReport groundReport = result.Report.Layers.Single(l => l.Layer == Layer.Ground);
            Console.WriteLine("  davis town forest floor: " + townForest + " of " + townTexels + " texels; blockiness " + GroundPictures.Measures(ground) + "; dry fields " + dryFields.ToString("P0"));
            // (Before ticket #97, 40% of these texels held forest floor: every street tree's canopy in the land cover.)
            Check(townForest < townTexels / 6, "the street and garden trees of downtown Davis paint no forest floor, only its parks' woods do: " + townForest + " of " + townTexels + " texels");
            Check(groundReport.Entries.Any(e => e.Feature == "Ground: scattered trees" && e.Outcome == Outcome.Skipped && e.Count > 0 && e.Reason.Contains("km²")),
                "the report says how much scattered tree cover is left unpainted: " + TreesPlaceTests.Reasons(result));
            Check(groundReport.Notes.Any(nt => nt.StartsWith("Approximated:") && nt.Contains("cannot show rock") && nt.Contains("dry summers")),
                "the report says plainly what is approximated and what the slots cannot show: " + string.Join(" | ", groundReport.Notes));
            (long _, double hardShare, double _) = GroundPictures.Blockiness(ground);
            Check(hardShare < 0.015 && GroundPictures.LargestFlatSquareMetres(ground) < 200, "Davis is blended and varied, not blocky: " + GroundPictures.Measures(ground));

            SharedChecks(result, ground, place);
            return 13 + ReportChecks;
        }

        private static async Task<int> MountHorebFieldsFollowRealBoundaries()
        {
            TestPlace place = TestPlaces.MountHoreb;
            ImportResult? result = await Plan(place, Layer.Terrain, Layer.Water, Layer.Roads, Layer.Ground);
            if (result == null) return 0;
            GroundPlan ground = result.Plan.Ground ?? throw new Exception("Mount Horeb has no ground plan: " + TreesPlaceTests.Reasons(result));
            RoadsPlan roads = result.Plan.Roads ?? throw new Exception("Mount Horeb has no roads plan: " + TreesPlaceTests.Reasons(result));
            int n = ground.Resolution;

            // Each field's long axis from its second moments. The old invented patchwork had one slant
            // over the whole map; real fields (section lines, roads on the ridges, contour strips) do not.
            var sum = new Dictionary<int, double[]>();
            for (int r = 0; r < n; r++)
                for (int c = 0; c < n; c++)
                {
                    int field = ground.FieldAt(r, c);
                    if (field == 0) continue;
                    if (!sum.TryGetValue(field, out double[]? s)) sum[field] = s = new double[6];
                    s[0]++; s[1] += c; s[2] += r; s[3] += (double)c * c; s[4] += (double)r * r; s[5] += (double)c * r;
                }
            double hectaresPerCell = ground.CellMetres * ground.CellMetres / 1e4;
            var sizes = sum.Values.Select(s => s[0] * hectaresPerCell).OrderBy(h => h).ToList();
            var bins = new int[12];
            int elongated = 0;
            foreach (double[] s in sum.Values)
            {
                if (s[0] * hectaresPerCell < 2) continue;
                double mc = s[1] / s[0], mr = s[2] / s[0];
                double xx = s[3] / s[0] - mc * mc, yy = s[4] / s[0] - mr * mr, xy = s[5] / s[0] - mc * mr;
                double elongation = Math.Sqrt((xx - yy) * (xx - yy) + 4 * xy * xy) / (xx + yy);
                if (elongation < 0.3) continue; // too round to have a long edge
                elongated++;
                double angle = (0.5 * Math.Atan2(2 * xy, xx - yy) * 180 / Math.PI + 180) % 180;
                bins[Math.Min(11, (int)(angle / 15))]++;
            }

            // Where two fields meet, a planned road, a mapped field edge or other ground is close by:
            // here the roads alone, drawn by the test from the plan.
            var nearRoad = new bool[n * n];
            foreach (RoadSubmission piece in roads.Submissions)
                for (int k = 0; k <= 64; k++)
                {
                    double t = k / 64d, u = 1 - t;
                    double x = u * u * u * piece.Start.X + 3 * u * u * t * piece.Control1.X + 3 * u * t * t * piece.Control2.X + t * t * t * piece.End.X;
                    double z = u * u * u * piece.Start.Z + 3 * u * u * t * piece.Control1.Z + 3 * u * t * t * piece.Control2.Z + t * t * t * piece.End.Z;
                    int c0 = (int)Math.Floor((x + ground.MapSizeMetres / 2) / ground.CellMetres), r0 = (int)Math.Floor((ground.MapSizeMetres / 2 - z) / ground.CellMetres);
                    for (int dr = -3; dr <= 3; dr++)
                        for (int dc = -3; dc <= 3; dc++)
                            if (r0 + dr >= 0 && r0 + dr < n && c0 + dc >= 0 && c0 + dc < n) nearRoad[(r0 + dr) * n + c0 + dc] = true;
                }
            int meetings = 0, byRoad = 0;
            for (int r = 0; r < n; r++)
                for (int c = 0; c + 1 < n; c++)
                {
                    int a = ground.FieldAt(r, c), b = ground.FieldAt(r, c + 1);
                    if (a == 0 || b == 0 || a == b) continue;
                    meetings++;
                    if (nearRoad[r * n + c]) byRoad++;
                }

            double median = sizes.Count == 0 ? 0 : sizes[sizes.Count / 2];
            int farmland = Enum.GetValues(typeof(GroundClass)).Cast<GroundClass>().Where(GroundPaintTable.IsFarmland).Sum(k => ground.CellCount(k));
            Console.WriteLine("  mount horeb ground: " + ground.FieldCount + " fields, median " + median.ToString("0.0") + " ha; long axes of " + elongated
                + " elongated fields in 15-degree bins " + string.Join(" ", bins) + "; " + byRoad + " of " + meetings + " field meetings beside a road; farmland "
                + farmland + " cells, calm " + ground.CellCount(GroundClass.Cropland));
            Check(farmland > n * n / 10, "Mount Horeb is farm country: " + farmland + " farmland cells");
            Check(ground.FieldCount > 200 && median > 0.5 && median < 150, "the cropland is cut into real-sized fields: " + ground.FieldCount + " fields, median " + median.ToString("0.0") + " ha");
            Check(elongated > 50 && bins.Max() < elongated * 35 / 100, "fields lie every way the land does, not along one invented slant: " + string.Join(" ", bins));
            Check(meetings > 0 && byRoad > meetings / 3, "roads are field edges: " + byRoad + " of " + meetings + " field meetings lie beside a road");

            // Wisconsin in summer is mostly green crops: most fields are left to the game's grass, few show bare earth.
            int fieldCells = ground.CellCount(GroundClass.FarmlandPloughed) + ground.CellCount(GroundClass.FarmlandStubble) + ground.CellCount(GroundClass.FarmlandGreen);
            double green = (double)ground.CellCount(GroundClass.FarmlandGreen) / fieldCells, ploughed = (double)ground.CellCount(GroundClass.FarmlandPloughed) / fieldCells;
            Check(green > 0.5 && ploughed < 0.25, "Wisconsin's fields are mostly green, not bare dirt: green " + green.ToString("P0") + ", ploughed " + ploughed.ToString("P0"));

            // Ticket #97: no blocks. Few painted texels sit on a hard step, and no large square holds one exact paint value.
            (long painted, double hardShare, double _) = GroundPictures.Blockiness(ground);
            Console.WriteLine("  mount horeb blockiness: " + GroundPictures.Measures(ground) + "; fields green " + green.ToString("P0") + ", ploughed " + ploughed.ToString("P0"));
            Check(painted > 1000000 && hardShare < 0.015, "edges are blended, not stepped: " + hardShare.ToString("P2") + " of painted texels on a hard step");
            double flat = GroundPictures.LargestFlatSquareMetres(ground);
            Check(flat < 200, "large areas vary gently instead of one flat block: largest flat square " + flat.ToString("0") + " m");

            SharedChecks(result, ground, place);
            return 7 + ReportChecks;
        }
        private static async Task<int> YosemiteGraniteIsLeftToTheGamesRock()
        {
            TestPlace place = TestPlaces.Yosemite;
            ImportResult? result = await Plan(place, Layer.Terrain, Layer.Water, Layer.Ground);
            if (result == null) return 0;
            GroundPlan ground = result.Plan.Ground ?? throw new Exception("Yosemite has no ground plan: " + TreesPlaceTests.Reasons(result));
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("Yosemite has no terrain plan: " + TreesPlaceTests.Reasons(result));

            int steep = 0, steepPainted = 0, bare = 0, barePainted = 0, flatForest = 0;
            double step = ground.CellMetres;
            for (int r = 1; r < ground.Resolution - 1; r += 3)
                for (int c = 1; c < ground.Resolution - 1; c += 3)
                {
                    (double x, double z) = ground.CellCentre(r, c);
                    double dx = (terrain.HeightAt(x + step, z) - terrain.HeightAt(x - step, z)) / (2 * step);
                    double dz = (terrain.HeightAt(x, z + step) - terrain.HeightAt(x, z - step)) / (2 * step);
                    double slope = Math.Atan(Math.Sqrt(dx * dx + dz * dz)) * 180 / Math.PI;
                    bool painted = PaintAt(ground, x, z) > 0;
                    if (slope > 42) { steep++; if (painted) steepPainted++; }
                    if (ground.ClassAt(r, c) == GroundClass.Bare) { bare++; if (painted) barePainted++; }
                    if (slope < 10 && ground.ClassAt(r, c) == GroundClass.ForestFloor && painted) flatForest++;
                }
            Console.WriteLine("  yosemite ground: " + steep + " steep samples (" + steepPainted + " painted), " + bare + " bare (" + barePainted + " painted), "
                + flatForest + " painted forest floor on flat ground; steep cells " + ground.SteepCells);
            Check(steep > 2000 && steepPainted < steep / 20, "the granite walls are not painted: " + steepPainted + " of " + steep + " samples steeper than 42 degrees");
            Check(bare > 500 && barePainted <= bare / 50, "bare rock is left to the game's rock: " + barePainted + " of " + bare + " samples painted");
            Check(flatForest > 500, "the forest on the valley floor gets its forest floor: " + flatForest + " samples");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Ground);
            Check(report.Entries.Any(e => e.Feature == "Ground: steep slopes" && e.Outcome == Outcome.Skipped && e.Reason.Contains("km²") && e.Reason.Contains("rock")),
                "the report says how much steep ground is left to the game's rock: " + TreesPlaceTests.Reasons(result));

            SharedChecks(result, ground, place);
            return 4 + ReportChecks;
        }

        private static async Task<int> InnsbruckRockAboveTheTreeLineIsLeftToTheGame()
        {
            TestPlace place = TestPlaces.Innsbruck;
            ImportResult? result = await Plan(place, Layer.Terrain, Layer.Water, Layer.Ground);
            if (result == null) return 0;
            GroundPlan ground = result.Plan.Ground ?? throw new Exception("Innsbruck has no ground plan: " + TreesPlaceTests.Reasons(result));
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("Innsbruck has no terrain plan: " + TreesPlaceTests.Reasons(result));

            int bare = ground.CellCount(GroundClass.Bare);
            var heights = new List<double>();
            var bareHeights = new List<double>();
            int barePainted = 0;
            for (int r = 0; r < ground.Resolution; r += 8)
                for (int c = 0; c < ground.Resolution; c += 8)
                {
                    (double x, double z) = ground.CellCentre(r, c);
                    double h = terrain.HeightAt(x, z);
                    heights.Add(h);
                    if (ground.ClassAt(r, c) != GroundClass.Bare) continue;
                    bareHeights.Add(h);
                    if (PaintAt(ground, x, z) > 0) barePainted++;
                }
            heights.Sort();
            double topQuarter = heights[heights.Count * 3 / 4];
            int high = bareHeights.Count(h => h >= topQuarter);
            Console.WriteLine("  innsbruck ground: bare " + bare + " cells, " + high + " of " + bareHeights.Count + " samples in the highest quarter; forest floor "
                + ground.CellCount(GroundClass.ForestFloor) + ", steep cells " + ground.SteepCells);
            Check(bare > 8000, "the Nordkette's rock above the tree line is found: " + bare + " cells");
            Check(high > bareHeights.Count * 6 / 10, "most bare ground is in the highest quarter of the map: " + high + " of " + bareHeights.Count);
            Check(barePainted <= bareHeights.Count / 50, "bare rock is left to the game's own rock, not painted as dirt: " + barePainted + " samples painted");

            SharedChecks(result, ground, place);
            return 3 + ReportChecks;
        }

        private static async Task<int> TheSameRequestGivesTheSamePaint()
        {
            ImportResult? first = await Plan(TestPlaces.Davis, Layer.Ground);
            ImportResult? second = await Plan(TestPlaces.Davis, Layer.Ground);
            if (first == null || second == null) return 0;
            Check(first.Plan.Ground!.PackedTexels.SequenceEqual(second.Plan.Ground!.PackedTexels), "two plans of one request paint the same");
            return 1;
        }

        private static async Task<int> AFailedCoverDownloadLeavesOpenStreetMapPaint()
        {
            TestPlace place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Water, Layer.Ground }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, new FailingSource(recorded, r => r.Identity.Provider.ProviderId.Value == "esa-worldcover"), null, CancellationToken.None);
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Ground);
            Check(report.Entries.Any(e => e.Outcome == Outcome.Skipped && e.Feature == "Land cover" && e.Reason.Contains("network unreachable")),
                "the report says the land cover download failed: " + TreesPlaceTests.Reasons(result));
            Check(result.Plan.Water != null, "the water still plans");
            GroundPlan? ground = result.Plan.Ground;
            int farmland = ground == null ? 0 : Enum.GetValues(typeof(GroundClass)).Cast<GroundClass>().Where(GroundPaintTable.IsFarmland).Sum(k => ground.CellCount(k));
            Check(farmland > 0, "OpenStreetMap farmland is still painted: " + farmland + " cells");
            return 3;
        }

        private static async Task<int> YosemitePreviewPaintsMappedRockAndKeepsCliffsBare()
        {
            TestPlace place = TestPlaces.Yosemite;
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null) return 0;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Ground }, place.MapSizeMetres)
            {
                PreviewMappedGroundPaint = true
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            GroundPlan ground = result.Plan.Ground!;
            Check(ground.TerrainSet == TerrainSet.Alpine, "Yosemite has the alpine gravel slot");

            int gravel = 0, gravelOnCliffs = 0;
            TerrainPlan terrain = result.Plan.Terrain!;
            double half = ground.MapSizeMetres / 2, d = ground.CellMetres;
            for (int row = 0; row < ground.Texels; row += 4)
                for (int col = 0; col < ground.Texels; col += 4)
                {
                    if (ground.TexelWeight(GroundPaintTable.DirtSlot, row, col) == 0) continue;
                    double x = -half + (col + 0.5) * ground.TexelMetres, z = -half + (row + 0.5) * ground.TexelMetres;
                    double dx = (terrain.HeightAt(x + d, z) - terrain.HeightAt(x - d, z)) / (2 * d);
                    double dz = (terrain.HeightAt(x, z + d) - terrain.HeightAt(x, z - d)) / (2 * d);
                    double slope = Math.Atan(Math.Sqrt(dx * dx + dz * dz)) * 180 / Math.PI;
                    if (slope < 25 && ground.ClassAtPoint(x, z) == GroundClass.Bare) gravel++;
                    if (slope > 40) gravelOnCliffs++;
                }
            Console.WriteLine("  Yosemite preview: " + gravel + " sampled gravel texels on gentle bare ground, " + gravelOnCliffs + " on slopes over 40 degrees");
            Check(gravel > 500, "Yosemite's mapped rock and scree get alpine gravel on gentle ground: " + gravel + " sampled texels");
            Check(gravelOnCliffs == 0, "Yosemite gets no gravel paint on slopes over 40 degrees: " + gravelOnCliffs + " sampled texels");
            return 3;
        }

        private static async Task<int> RioPreviewPaintsMappedTidalFlatsAsSand()
        {
            TestPlace place = TestPlaces.RioTidalFlats;
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null) return 0;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Ground }, place.MapSizeMetres);
            ImportResult before = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            request.PreviewMappedGroundPaint = true;
            ImportResult after = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            Check(before.Plan.Terrain != null && before.Plan.Water != null && before.Plan.Ground != null && after.Plan.Ground != null,
                "Rio has a terrain, water and ground replay: " + TreesPlaceTests.Reasons(after));

            GroundPlan oldPaint = before.Plan.Ground!, newPaint = after.Plan.Ground!;
            int tidalSand = 0;
            for (int row = 0; row < newPaint.Resolution; row++)
                for (int col = 0; col < newPaint.Resolution; col++)
                {
                    if (oldPaint.ClassAt(row, col) != GroundClass.Wetland) continue;
                    (double x, double z) = newPaint.CellCentre(row, col);
                    if (oldPaint.TexelWeightAtPoint(GroundPaintTable.ForestFloorSlot, x, z) > 0
                        && oldPaint.TexelWeightAtPoint(GroundPaintTable.SandSlot, x, z) == 0
                        && newPaint.TexelWeightAtPoint(GroundPaintTable.SandSlot, x, z) > 0
                        && newPaint.TexelWeightAtPoint(GroundPaintTable.ForestFloorSlot, x, z) == 0) tidalSand++;
                }
            Console.WriteLine("  Rio tidal flats: " + tidalSand + " previously forest-floor cells now have sand");
            Check(tidalSand > 0, "Rio's mapped tidal flats get sand in place of forest floor: " + tidalSand + " cells");
            return 2;
        }

        private static async Task<int> DavisPreviewKeepsTheSamePaint()
        {
            TestPlace place = TestPlaces.Davis;
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null) return 0;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Ground }, place.MapSizeMetres);
            ImportResult before = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            request.PreviewMappedGroundPaint = true;
            ImportResult after = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            Check(before.Plan.Ground!.PackedTexels.SequenceEqual(after.Plan.Ground!.PackedTexels), "the preview leaves Davis ground paint byte-for-byte unchanged");
            return 1;
        }

        private const int ReportChecks = 5;

        /// <summary>Checks every place plan shares: no paint on water, classes without paint stay bare, and the report.</summary>
        private static void SharedChecks(ImportResult result, GroundPlan ground, TestPlace place)
        {
            WaterPlan? water = result.Plan.Water;
            int wet = 0, wetSamples = 0, unpaintedClassPainted = 0;
            for (int r = 0; r < ground.Resolution; r += 2)
                for (int c = 0; c < ground.Resolution; c += 2)
                {
                    (double x, double z) = ground.CellCentre(r, c);
                    if (water != null && water.IsWaterAt(x, z)) { wetSamples++; if (PaintAt(ground, x, z) > 0) wet++; }
                    // A cell whose class has no paint and whose neighbours share it holds none (edges of others may soften into it).
                    GroundClass kind = ground.ClassAt(r, c);
                    int reach = GroundPaintTable.PaintReachCells;
                    if (GroundPaintTable.For(kind, ground.TerrainSet) != null || r < reach || c < reach || r >= ground.Resolution - reach || c >= ground.Resolution - reach) continue;
                    bool inside = true;
                    for (int dr = -reach; dr <= reach && inside; dr++)
                        for (int dc = -reach; dc <= reach && inside; dc++)
                            inside = GroundPaintTable.For(ground.ClassAt(r + dr, c + dc), ground.TerrainSet) == null;
                    if (inside && PaintAt(ground, x, z) > 0) unpaintedClassPainted++;
                }
            Check(water != null, place.Name + " has a water plan");
            Check(wet == 0, place.Name + ": no paint on water: " + wet + " of " + wetSamples + " water samples painted");
            Check(unpaintedClassPainted == 0, place.Name + ": ground left to the game holds no paint: " + unpaintedClassPainted + " samples painted");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Ground);
            Console.WriteLine("  " + place.Name + " ground report: " + string.Join("; ", report.Entries.Where(e => e.Feature.StartsWith("Ground: ") && e.Reason.Contains(" km²")).Select(e => e.Feature.Substring(8) + " " + e.Reason.Split(new[] { " km" }, StringSplitOptions.None)[0] + " km2"))
                + " | " + report.Notes.First(n => n.StartsWith("Splatmap")));
            int painted = Enum.GetValues(typeof(GroundClass)).Cast<GroundClass>().Where(k => GroundPaintTable.For(k, ground.TerrainSet) != null).Sum(k => ground.CellCount(k));
            int built = report.Entries.Where(e => e.Outcome == Outcome.Built).Sum(e => e.Count);
            Check(built == painted && report.Entries.Where(e => e.Outcome == Outcome.Built).All(e => e.Reason.Contains("km²") && e.Reason.Contains("slot")),
                place.Name + ": the report lists each painted class with its cells, area and slot: " + built + " against " + painted + "; " + TreesPlaceTests.Reasons(result));
            Check(report.Notes.Any(n => n.Contains("Splatmap") && n.Contains("km²")), place.Name + ": the notes give the painted area per slot: " + string.Join(" | ", report.Notes));
        }

        /// <summary>The sum of the four slots' weights at a point.</summary>
        private static int PaintAt(GroundPlan ground, double x, double z)
        {
            int sum = 0;
            for (int slot = 1; slot <= GroundPlan.Slots; slot++) sum += ground.TexelWeightAtPoint(slot, x, z);
            return sum;
        }

        private static bool IsFarmland(GroundClass kind) => GroundPaintTable.IsFarmland(kind);

        private static GroundClass ClassNear(GroundPlan ground, MapCoordinateContext context, double latitude, double longitude)
        {
            Cs2HorizontalCoordinate p = context.RealToCS2(new Wgs84Coordinate(latitude, longitude));
            return ground.ClassAtPoint(p.X, p.Z);
        }

        /// <summary>
        /// Yosemite, 2026-12-03: its valley lies in a continental climate (Köppen Dsb) and the temperate terrain textures
        /// did not fit it. Innsbruck's fitted valley floor is lower but the relief still spans
        /// over 1,500 metres. Both get Alpine. Davis and Mount Horeb keep Temperate.
        /// </summary>
        private static async Task<int> MountainPlacesGetTheAlpineSet()
        {
            int checks = 0;
            foreach ((TestPlace place, bool alpine) in new[] { (TestPlaces.Yosemite, true), (TestPlaces.Davis, false), (TestPlaces.MountHoreb, false), (TestPlaces.Innsbruck, true) })
            {
                ImportResult? result = await Plan(place, Layer.Terrain, Layer.Water, Layer.Ground);
                if (result == null) continue;
                string[] notes = result.Report.Layers.Single(l => l.Layer == Layer.Ground).Notes.Where(n => n.StartsWith("Terrain textures", StringComparison.Ordinal)).ToArray();
                Console.WriteLine("  " + place.Name + " terrain textures: " + (notes.Length == 0 ? "by climate" : notes[0]));
                var expected = alpine ? TerrainSet.Alpine : TerrainSet.Temperate;
                Check(result.Plan.Ground?.TerrainSet == expected, place.Name + " planned terrain should be " + expected);
                Check(notes.Any(n => n.Contains("the alpine set")) == alpine, place.Name + " terrain report agrees with the plan");
                checks += 2;
            }
            return checks;
        }

        private static async Task<ImportResult?> Plan(TestPlace place, params Layer[] layers)
        {
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null) return null;
            var request = new ImportRequest(place.Latitude, place.Longitude, layers, place.MapSizeMetres)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue()
            };
            return await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
        }

        private static MapCoordinateContext Context(TestPlace place) =>
            MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);

        private sealed class FailingSource : ISourceData
        {
            private readonly ISourceData _inner;
            private readonly Func<Providers.Networking.DownloadRequestSpec, bool> _fails;

            public FailingSource(ISourceData inner, Func<Providers.Networking.DownloadRequestSpec, bool> fails) { _inner = inner; _fails = fails; }

            public Task<SourceResponse> FetchAsync(Providers.Networking.DownloadRequestSpec request, CancellationToken token) =>
                _fails(request) ? Task.FromResult(SourceResponse.Failed(null, "network unreachable")) : _inner.FetchAsync(request, token);
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
