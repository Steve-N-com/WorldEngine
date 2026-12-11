using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Ground;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The Ground Layer: one ground class per cell from OpenStreetMap land use (where it has a
    /// feature) or else ESA WorldCover (specks absorbed), nothing on water; cropland cut into fields
    /// only along real boundaries (<see cref="GroundFields"/>); bare rock and steep slopes left to
    /// the game's own rock; then the exact splatmap per texel with soft edges (<see cref="SplatmapPainter"/>).
    /// Reads the same WorldCover ranges and map tiles as the Trees and Water Layers. One failed
    /// source leaves the other's paint and is reported.
    /// </summary>
    internal static class GroundLayer
    {
        /// <summary>Cells per side of the class grid: 7 m on a 14,336 m map, near WorldCover's 10 m; two splatmap texels.</summary>
        public const int Resolution = 2048;

        /// <param name="terrain">The planned terrain, for the slopes; null leaves slopes unknown.</param>
        /// <param name="edges">Planned roads, paths and railways: field boundaries.</param>
        public static async Task<GroundPlan?> PlanAsync(ImportRequest request, MapCoordinateContext context, ISourceData source,
            IProgress<string>? progress, List<ReportEntry> report, CancellationToken token, WaterPlan? water, List<string> notes,
            TerrainPlan? terrain = null, IEnumerable<RoadSubmission>? edges = null, ClimatePlan? climate = null)
        {
            WorldCover? cover = null;
            string coverFailure = string.Empty;
            try
            {
                cover = await WorldCover.ReadAsync(context, source, progress, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                coverFailure = ex.Message;
            }

            VectorTileLandcover? landuse = null;
            string landuseFailure = string.Empty;
            try
            {
                WaterLayer.VectorTileSet tiles = await WaterLayer.DownloadTiles(context, source, progress, "Ground", "land use", token).ConfigureAwait(false);
                progress?.Report("Ground: reading land use");
                landuse = new VectorTileLandcover(context, tiles.Zoom, Resolution, request.PreviewMappedGroundPaint && terrain != null);
                for (int k = 0; k < tiles.Count; k++)
                {
                    token.ThrowIfCancellationRequested();
                    landuse.AddTile(tiles.X(k), tiles.Y(k), tiles.Bytes(k));
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                landuseFailure = ex.Message;
                landuse = null;
            }

            if (cover == null)
                report.Add(new ReportEntry(Outcome.Skipped, "Land cover", "the ESA WorldCover download failed, so "
                    + (landuse == null ? "no ground was painted" : "only OpenStreetMap land use was painted") + " (" + coverFailure + ")"));
            if (landuse == null)
                report.Add(new ReportEntry(Outcome.Skipped, "OpenStreetMap land use", "the OpenStreetMap land use download failed, so "
                    + (cover == null ? "no ground was painted" : "only the ESA WorldCover land cover was painted") + " (" + landuseFailure + ")"));
            if (cover == null && landuse == null) return null;

            progress?.Report("Ground: choosing the ground paint");
            TreeClimate zone = request.ForceClimateZone is int forced
                ? TreeClimate.For(forced, TreeClimate.RegionOf(context.CenterWgs84.LatitudeDegrees, context.CenterWgs84.LongitudeDegrees))
                : TreeClimate.ForMap(context);
            if (climate != null && !(request.ForceClimateZone is int))
                zone = zone.WithRain(climate.Months.Select(m => m.TemperatureCelsius).ToList(), climate.Months.Select(m => m.PrecipitationMillimetres).ToList(), context.CenterWgs84.LatitudeDegrees, context.CenterWgs84.LongitudeDegrees);
            bool dry = zone.Group == ClimateGroup.Arid || zone.Group == ClimateGroup.ColdSteppe || zone.Group == ClimateGroup.Mediterranean;
            // The game's terrain textures for the place's climate (its biomes, from game 1.7.0).
            TerrainSet set = TerrainSets.For(zone);
            {
                // Every eighth sample is enough for the median and the spread of the map's heights.
                double median = 0, relief = 0;
                if (terrain != null)
                {
                    var heights = new List<float>();
                    for (int r = 0; r < terrain.Resolution; r += 8)
                        for (int c = 0; c < terrain.Resolution; c += 8) heights.Add(terrain.HeightMetres(r, c));
                    heights.Sort();
                    median = heights[heights.Count / 2]; relief = heights[heights.Count * 19 / 20] - heights[heights.Count / 20];
                }
                TerrainSet byPlace = TerrainSets.For(zone, context.CenterWgs84.LatitudeDegrees, context.CenterWgs84.LongitudeDegrees, median, relief);
                if (byPlace != set)
                {
                    set = byPlace;
                    notes.Add(set == TerrainSet.Mediterranean
                        ? "Terrain textures: the Mediterranean set, for a Mediterranean climate in the lands around the Mediterranean Sea"
                        : "Terrain textures: the alpine set, for a mountain place in a continental climate (median height "
                            + median.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " m, " + relief.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " m between its low and high ground)");
                }
            }
            double scale = context.HorizontalScale;
            double size = context.GeometryProfile.Cs2WidthMeters, cell = size / Resolution;
            int n = Resolution;
            var classes = new byte[n * n];
            var fromCover = new bool[n * n];
            var wetCells = new bool[n * n];
            var builtUp = new bool[n * n];
            int wet = 0;
            Parallel.For(0, n, new ParallelOptions { CancellationToken = token }, r =>
            {
                int localWet = 0;
                double z = size / 2 - (r + 0.5) * cell;
                for (int c = 0; c < n; c++)
                {
                    double x = -size / 2 + (c + 0.5) * cell;
                    int i = r * n + c;
                    GroundClass? mapped = landuse?.At(r, c);
                    GroundClass kind = mapped ?? GroundClass.None;
                    if (mapped == null && cover != null)
                    {
                        Wgs84Coordinate p = context.CS2ToReal(new Cs2HorizontalCoordinate(x, z));
                        byte code = cover.ClassAt(p.LatitudeDegrees, p.LongitudeDegrees);
                        kind = GroundPaintTable.FromWorldCover(code, dry);
                        fromCover[i] = true;
                        builtUp[i] = code == WorldCoverBuiltUp;
                        if (builtUp[i] && set == TerrainSet.Arid && GroundPaintTable.AridTown != null) kind = GroundClass.Town;
                    }
                    if (water != null && water.IsWaterAt(x, z))
                    {
                        wetCells[i] = true;
                        if (kind != GroundClass.None) localWet++;
                        kind = GroundClass.None;
                    }
                    classes[i] = (byte)kind;
                }
                if (localWet > 0) Interlocked.Add(ref wet, localWet);
            });

            progress?.Report("Ground: smoothing the land cover");
            classes = AbsorbSpecks(classes, fromCover, wetCells, n, token);
            int scattered = ThinScatteredTrees(classes, fromCover, builtUp, n, token);

            progress?.Report("Ground: cutting the cropland into fields");
            var cuts = new bool[n * n];
            int edgeSources = 0;
            if (landuse != null)
                for (int i = 0; i < cuts.Length; i++) cuts[i] = landuse.IsFieldEdge(i / n, i % n);
            if (edges != null)
                foreach (RoadSubmission edge in edges) { MarkCurve(cuts, n, size, cell, edge); edgeSources++; }
            uint seed = Seed(context);
            GroundFields fields = GroundFields.Cut(classes, cuts, n, cell / scale, seed, GroundPaintTable.FieldSharesFor(dry));

            float[]? fade = null;
            int steep = 0;
            if (terrain != null)
            {
                progress?.Report("Ground: finding steep slopes");
                fade = new float[n * n];
                Parallel.For(0, n, new ParallelOptions { CancellationToken = token }, r =>
                {
                    int localSteep = 0;
                    double z = size / 2 - (r + 0.5) * cell;
                    for (int c = 0; c < n; c++)
                    {
                        double x = -size / 2 + (c + 0.5) * cell;
                        float keep = SlopeFade(terrain, cell, x, z);
                        fade[r * n + c] = keep;
                        if (keep == 0 && GroundPaintTable.For((GroundClass)classes[r * n + c], set) != null) localSteep++;
                    }
                    if (localSteep > 0) Interlocked.Add(ref steep, localSteep);
                });
            }

            progress?.Report("Ground: painting the splatmap texels");
            int texels = GroundPlan.SplatmapTexels;
            byte[] packed = SplatmapPainter.Paint(classes, n, fields, fade, texels, size, water == null ? (Func<double, double, bool>?)null : water.IsWaterAt,
                GroundPaintTable.FieldStripMetres * scale, seed, token, set);
            (int mappedGravel, int mappedSand) = landuse?.MappedPaintSlots is byte[] mappedSlots && terrain != null
                ? PaintMappedGround(packed, mappedSlots, wetCells, texels, size, terrain, water, set, token)
                : (0, 0);
            var plan = new GroundPlan(n, size, classes, fields.Ids, fields.Count, texels, packed, steep) { TerrainSet = set };
            report.Add(new ReportEntry(Outcome.Approximated, "Ground: terrain textures", "the game's " + TerrainSets.Name(set) + " set (" + TerrainSets.PrefabName(set)
                + "), chosen from the place's climate (" + zone.Group + "); its paint slots show " + string.Join(", ", Enumerable.Range(1, GroundPlan.Slots).Select(s => TerrainSets.Look(set, s)))));

            double cellKm2 = cell * cell / 1e6;
            foreach (GroundClass kind in (GroundClass[])Enum.GetValues(typeof(GroundClass)))
            {
                int count = plan.CellCount(kind);
                if (kind == GroundClass.Bare) count -= mappedGravel;
                if (kind == GroundClass.Wetland) count -= mappedSand;
                if (kind == GroundClass.None || count == 0) continue;
                GroundPaint? paint = GroundPaintTable.For(kind, set);
                string area = Km2(count * cellKm2);
                if (paint == null)
                    report.Add(new ReportEntry(Outcome.Skipped, "Ground: " + Name(kind), area + " left to the game's own "
                        + (kind == GroundClass.Bare ? "rock and dirt (the game draws rock by slope and height; no paint slot holds rock)" : "grass") + " (no paint)", count));
                else
                    report.Add(new ReportEntry(Outcome.Built, "Ground: " + Name(kind), area + " painted with slot " + paint.Slot + " ("
                        + TerrainSets.Look(set, paint.Slot) + " on the " + TerrainSets.Name(set) + " set) at " + (paint.Weight * 100 / 255) + "%", count));
            }
            if (mappedGravel > 0)
                report.Add(new ReportEntry(Outcome.Approximated, "Ground: mapped bare rock and scree",
                    Km2(mappedGravel * cellKm2) + " of source cells painted with alpine gravel (slot 3), fading out on steep slopes", mappedGravel));
            if (mappedSand > 0)
                report.Add(new ReportEntry(Outcome.Approximated, "Ground: mapped tidal flats and mud",
                    Km2(mappedSand * cellKm2) + " of source cells painted with sand (slot 4) on exposed ground", mappedSand));
            if (steep > 0)
                report.Add(new ReportEntry(Outcome.Skipped, "Ground: steep slopes", Km2(steep * cellKm2) + " of the ground above steeper than "
                    + GroundPaintTable.SteepBare.ToString("0", CultureInfo.InvariantCulture) + " degrees holds no paint (faded from "
                    + GroundPaintTable.SteepFadeStart.ToString("0", CultureInfo.InvariantCulture) + " degrees), so the game's own rock shows", steep));
            if (scattered > 0)
                report.Add(new ReportEntry(Outcome.Skipped, "Ground: scattered trees", Km2(scattered * cellKm2) + " of tree cover that is no wood is left to the game's own grass (no forest floor): lone trees and single rows (under "
                    + (GroundPaintTable.ForestDensityLow * 100).ToString("0", CultureInfo.InvariantCulture) + "% tree cover within "
                    + (GroundPaintTable.ForestDensityCells * cell).ToString("0", CultureInfo.InvariantCulture) + " m) and the street and garden trees of towns (land cover trees with "
                    + (GroundPaintTable.TownTreesBuiltShare * 100).ToString("0", CultureInfo.InvariantCulture) + "% or more built-up land within "
                    + (GroundPaintTable.TownTreesCells * cell).ToString("0", CultureInfo.InvariantCulture) + " m; mapped woods stay)", scattered));
            if (wet > 0) report.Add(new ReportEntry(Outcome.Skipped, "Ground on water", "the sea, lakes, rivers and canals are not painted", wet));
            if (plan.PaintedTexels == 0) report.Add(new ReportEntry(Outcome.Skipped, "Ground", "no cropland, sand, dry grass, forest floor or wetland to paint within the map"));

            double texelKm2 = plan.TexelMetres * plan.TexelMetres / 1e6;
            var slots = new List<string>();
            for (int slot = 1; slot <= GroundPlan.Slots; slot++)
                slots.Add("slot " + slot + " (" + (request.PreviewMappedGroundPaint ? TerrainSets.Look(set, slot) : GroundPaintTable.DefaultLook(slot))
                    + ") " + Km2(plan.PaintedTexelsOf(slot) * texelKm2));
            notes.Add("Splatmap: " + texels + " x " + texels + " texels of " + plan.TexelMetres.ToString("0.0#", CultureInfo.InvariantCulture)
                + " m, written as planned per texel with soft edges; painted " + string.Join(", ", slots) + ".");
            notes.Add("Sources: " + (landuse != null ? "OpenStreetMap land use (" + landuse.Features.ToString("N0", CultureInfo.InvariantCulture) + " features)" : "no OpenStreetMap land use")
                + (cover != null ? ", ESA WorldCover 2021 elsewhere" : ", no ESA WorldCover") + "; climate " + KoppenGeiger.Symbol(zone.Code) + (dry ? " (dry: grassland painted as dry grass)" : "")
                + "; cells of " + cell.ToString("0.#", CultureInfo.InvariantCulture) + " m. "
                + fields.Count.ToString("N0", CultureInfo.InvariantCulture) + " fields cut along mapped field edges, " + edgeSources.ToString("N0", CultureInfo.InvariantCulture)
                + " planned road, path and rail pieces, tree lines and water; " + Km2(plan.CellCount(GroundClass.Cropland) * cellKm2)
                + " of cropland with no boundaries to cut it is one calm look. "
                + (terrain == null ? "No terrain plan: steep slopes are not known and may be painted. " : "")
                + "The paint replaces any paint on the map and is saved with it.");
            if (request.PreviewMappedGroundPaint)
                notes.Add(terrain == null
                    ? "Ground paint preview skipped: the terrain plan is needed to protect steep slopes."
                    : "Ground paint preview: mapped bare rock and scree use gravel on the alpine set and exposed tidal flats and mud use sand. "
                        + "Cells in water or too steep for paint keep their usual look.");
            double[] shares = GroundPaintTable.FieldSharesFor(dry);
            notes.Add("Approximated: the four paint slots show only dry grass, forest floor, light dirt and sand (on the default map); they cannot show rock, gravel, snow, "
                + "paving or real crop colours, so "
                + (mappedGravel > 0 ? "steep slopes and the remaining bare ground are left to the game" : "bare rock and steep slopes are left to the game's own rock")
                + " and green crops to its grass. Each field's look is not observed: "
                + "it is picked by a stable hash in this climate's shares (" + Percent(shares[0]) + " ploughed, " + Percent(shares[1]) + " stubble, " + Percent(shares[2]) + " green"
                + (dry ? ", dry summers" : ", wet summers") + "), with its own strength. Edges are blended over about "
                + (2 * GroundPaintTable.SoftEdgeCells * cell).ToString("0", CultureInfo.InvariantCulture) + " m with a gentle wobble (sand and the water's edge stay sharp), forest floor needs tree cover all around (single trees paint nothing), "
                + "and large areas vary gently in strength: drawn, not mapped.");
            return plan;
        }

        private static float SlopeFade(TerrainPlan terrain, double cell, double x, double z)
        {
            double dx = (terrain.HeightAt(x + cell, z) - terrain.HeightAt(x - cell, z)) / (2 * cell);
            double dz = (terrain.HeightAt(x, z + cell) - terrain.HeightAt(x, z - cell)) / (2 * cell);
            double slope = Math.Atan(Math.Sqrt(dx * dx + dz * dz)) * 180 / Math.PI;
            double t = (slope - GroundPaintTable.SteepFadeStart) / (GroundPaintTable.SteepBare - GroundPaintTable.SteepFadeStart);
            return (float)(t <= 0 ? 1 : t >= 1 ? 0 : 1 - t * t * (3 - 2 * t));
        }

        /// <summary>Apply the preview only inside mapped cells, so the existing paint outside their outlines stays exact.</summary>
        private static (int Gravel, int Sand) PaintMappedGround(byte[] packed, byte[] slots, bool[] wetCells, int texels, double size,
            TerrainPlan terrain, WaterPlan? water, TerrainSet set, CancellationToken token)
        {
            int subdivisions = texels / Resolution;
            double cell = size / Resolution, texel = size / texels, half = size / 2;
            int gravel = 0, sand = 0;
            Parallel.For(0, Resolution, new ParallelOptions { CancellationToken = token }, row =>
            {
                int localGravel = 0, localSand = 0;
                for (int col = 0; col < Resolution; col++)
                {
                    int cellIndex = row * Resolution + col, slot = slots[cellIndex];
                    if (slot == 0 || wetCells[cellIndex] || (slot == GroundPaintTable.DirtSlot && set != TerrainSet.Alpine)) continue;
                    bool painted = false;
                    for (int dy = 0; dy < subdivisions; dy++)
                        for (int dx = 0; dx < subdivisions; dx++)
                        {
                            int ty = texels - 1 - (row * subdivisions + dy), tx = col * subdivisions + dx;
                            double x = -half + (tx + 0.5) * texel, z = -half + (ty + 0.5) * texel;
                            int weight = (int)Math.Round(15 * SlopeFade(terrain, cell, x, z));
                            if (weight == 0 || (water != null && water.IsWaterAt(x, z))) continue;
                            int index = (ty * texels + tx) * 2;
                            packed[index] = 0;
                            // Slots 3 and 4 share the second byte, with slot 4 in the high nibble.
                            packed[index + 1] = (byte)(slot == GroundPaintTable.DirtSlot ? weight : weight << 4);
                            painted = true;
                        }
                    if (!painted) continue;
                    if (slot == GroundPaintTable.DirtSlot) localGravel++;
                    else localSand++;
                }
                Interlocked.Add(ref gravel, localGravel);
                Interlocked.Add(ref sand, localSand);
            });
            return (gravel, sand);
        }

        /// <summary>
        /// A land cover cell takes the most common class around it when its own is rarer there: specks
        /// of one or two cells vanish, the outlines of mapped features and water stay exact.
        /// </summary>
        private static byte[] AbsorbSpecks(byte[] classes, bool[] fromCover, bool[] wet, int n, CancellationToken token)
        {
            int radius = GroundPaintTable.SpeckleRadiusCells, kinds = Enum.GetValues(typeof(GroundClass)).Length;
            var result = (byte[])classes.Clone();
            Parallel.For(0, n, new ParallelOptions { CancellationToken = token }, r =>
            {
                var counts = new int[kinds];
                for (int c = 0; c < n; c++)
                {
                    int i = r * n + c;
                    if (!fromCover[i] || wet[i]) continue;
                    Array.Clear(counts, 0, kinds);
                    for (int rr = Math.Max(0, r - radius); rr <= Math.Min(n - 1, r + radius); rr++)
                        for (int cc = Math.Max(0, c - radius); cc <= Math.Min(n - 1, c + radius); cc++)
                            if (!wet[rr * n + cc]) counts[classes[rr * n + cc]]++;
                    int own = classes[i], best = own;
                    for (int k = 0; k < kinds; k++) if (counts[k] > counts[best]) best = k;
                    result[i] = (byte)best;
                }
            });
            return result;
        }

        /// <summary>ESA WorldCover's built-up class.</summary>
        private const byte WorldCoverBuiltUp = 50;

        /// <summary>
        /// Tree cover cells that are no wood become <see cref="GroundClass.None"/> (the game's grass):
        /// too little tree cover around them (lone trees, a single row), or, for land cover trees,
        /// buildings and streets close around them (a town's street and garden trees; a mapped wood
        /// stays). Forest floor belongs under woods. Returns how many.
        /// </summary>
        private static int ThinScatteredTrees(byte[] classes, bool[] fromCover, bool[] builtUp, int n, CancellationToken token)
        {
            var trees = new float[classes.Length];
            var built = new float[classes.Length];
            for (int i = 0; i < classes.Length; i++)
            {
                if (classes[i] == (byte)GroundClass.ForestFloor) trees[i] = 1;
                if (builtUp[i]) built[i] = 1;
            }
            float[] density = SplatmapPainter.Blur(trees, n, GroundPaintTable.ForestDensityCells, token);
            float[] town = SplatmapPainter.Blur(built, n, GroundPaintTable.TownTreesCells, token);
            int thinned = 0;
            for (int i = 0; i < classes.Length; i++)
                if (trees[i] > 0 && (density[i] < GroundPaintTable.ForestDensityLow || (fromCover[i] && town[i] >= GroundPaintTable.TownTreesBuiltShare)))
                {
                    classes[i] = (byte)GroundClass.None;
                    thinned++;
                }
            return thinned;
        }

        /// <summary>Marks the cells a planned piece's curve crosses.</summary>
        private static void MarkCurve(bool[] cuts, int n, double size, double cell, RoadSubmission piece)
        {
            RoadPoint a = piece.Start, b = piece.Control1, c = piece.Control2, d = piece.End;
            double length = Distance(a, b) + Distance(b, c) + Distance(c, d);
            int steps = Math.Max(1, Math.Min(100000, (int)Math.Ceiling(length / (cell * 0.5))));
            for (int s = 0; s <= steps; s++)
            {
                double t = s / (double)steps, u = 1 - t;
                double x = u * u * u * a.X + 3 * u * u * t * b.X + 3 * u * t * t * c.X + t * t * t * d.X;
                double z = u * u * u * a.Z + 3 * u * u * t * b.Z + 3 * u * t * t * c.Z + t * t * t * d.Z;
                int column = (int)Math.Floor((x + size / 2) / cell), row = (int)Math.Floor((size / 2 - z) / cell);
                if (row >= 0 && row < n && column >= 0 && column < n) cuts[row * n + column] = true;
            }
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static string Percent(double share) => (share * 100).ToString("0", CultureInfo.InvariantCulture) + "%";

        private static string Km2(double km2) => km2.ToString("0.00", CultureInfo.InvariantCulture) + " km²";

        private static string Name(GroundClass kind)
        {
            switch (kind)
            {
                case GroundClass.FarmlandPloughed: return "ploughed fields";
                case GroundClass.FarmlandStubble: return "stubble fields";
                case GroundClass.FarmlandGreen: return "green fields";
                case GroundClass.Cropland: return "cropland without field boundaries";
                case GroundClass.DryGrass: return "dry grass and shrubland";
                case GroundClass.Bare: return "bare rock and sparse ground";
                case GroundClass.Sand: return "sand and beaches";
                case GroundClass.ForestFloor: return "forest floor";
                case GroundClass.Wetland: return "wetland";
                case GroundClass.Town: return "built-up land";
                default: return kind.ToString();
            }
        }

        /// <summary>The field looks' seed: follows from where the map is, so the same request gives the same fields.</summary>
        private static uint Seed(MapCoordinateContext context)
        {
            long lat = BitConverter.DoubleToInt64Bits(context.CenterWgs84.LatitudeDegrees), lon = BitConverter.DoubleToInt64Bits(context.CenterWgs84.LongitudeDegrees);
            return TreeScatter.Mix((uint)lat ^ TreeScatter.Mix((uint)(lat >> 32) ^ TreeScatter.Mix((uint)lon ^ TreeScatter.Mix((uint)(lon >> 32) ^ 0x51ED270Bu))));
        }
    }
}
