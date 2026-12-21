using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Ground;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Tests
{
    internal static class BiomeSweep
    {
        // Explicit record mode only. Read existing recordings before contacting any provider.
        private sealed class Sources : ISourceData
        {
            public readonly List<ISourceData> Items = new List<ISourceData>();
            public async Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                SourceResponse result = SourceResponse.Failed(null, "missing recording");
                foreach (var item in Items)
                {
                    result = await item.FetchAsync(request, token);
                    if (result.Succeeded) break;
                }
                return result;
            }
        }

        private static TreeSpeciesInfo[] Catalogue() =>
            File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "trees-170.csv"))
                .Select(line => line.Split(',')).Select(s => new TreeSpeciesInfo(s[0], float.Parse(s[1]))).ToArray();

        private static async Task<int> CheckImports(ISourceData source)
        {
            BiomeTests.Run();
            var species = Catalogue();
            foreach (var (name, lat, lon, expected) in new[]
            {
                ("Long Beach", 33.77, -118.19, TerrainSet.Temperate),
                ("Cairo", 30.0444, 31.2357, TerrainSet.Arid),
                ("Alice Springs", -23.698, 133.8807, TerrainSet.Arid),
                ("Phoenix", 33.4484, -112.074, TerrainSet.Arid),
                ("Davis", 38.5449, -121.7405, TerrainSet.Temperate),
                ("Barcelona", 41.3874, 2.1686, TerrainSet.Mediterranean)
            })
            {
                var request = new ImportRequest(lat, lon, new[] { Layer.Climate, Layer.Ground, Layer.Trees }, 14336)
                    { TreeDensity = TreeDensity.High, TreeSpecies = species };
                var import = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
                string Note(Layer layer, string prefix) => import.Report.Layers.Single(l => l.Layer == layer)
                    .Notes.Single(n => n.StartsWith(prefix, StringComparison.Ordinal));
                string rule = Note(Layer.Ground, "Biome:");
                Console.WriteLine($"{name}: {import.Plan.Ground?.TerrainSet}, {rule}");
                if (import.Plan.Ground is GroundPlan ground && ground.TerrainSet == TerrainSet.Arid)
                {
                    Console.WriteLine($"Arid green paint: {ground.PaintedTexelsOf(1)} texels, lawns {ground.CellCount(GroundClass.Lawn)} cells, green fields {ground.CellCount(GroundClass.FarmlandGreen)}, unbounded crops {ground.CellCount(GroundClass.Cropland)}");
                    if (ground.PaintedTexelsOf(1) == 0) throw new InvalidDataException("Missing green paint for " + name);
                }
                Console.WriteLine(Note(Layer.Trees, "Species mix:"));
                if (import.Plan.Ground?.TerrainSet != expected || import.Plan.Climate == null ||
                    Note(Layer.Trees, "Biome:") != rule || rule.Contains("unavailable"))
                    throw new InvalidDataException("Unexpected biome or missing input for " + name);
                var trees = import.Plan.Trees ?? throw new InvalidDataException("Missing trees for " + name);
                int desertPlants = 0;
                for (int i = 0; i < trees.Count; i++)
                {
                    var genus = species[trees.Species(i, species)].Genus;
                    if (genus == TreeGenus.Cactus || genus == TreeGenus.Succulent) desertPlants++;
                }
                Console.WriteLine($"{desertPlants} desert plants of {trees.Count}");
                if (trees.Count == 0 || (desertPlants > 0) != (name == "Phoenix"))
                    throw new InvalidDataException("Unexpected desert plant count for " + name);
            }
            return 0;
        }

        // Same 1.7.0f1 catalogue, cells and seeds for either build. A species sample,
        // excluding mapped trees and clearances, not a count of an entire Import.
        private static string Top(TreeClimate zone, MapCoordinateContext context, WorldCover cover, TerrainPlan? terrain)
        {
            var species = Catalogue();
            double lat = context.CenterWgs84.LatitudeDegrees;
            var forest = new ForestClimate(lat, terrain, 14336, zone);
            var xs = new List<float>();
            var zs = new List<float>();
            var seeds = new List<uint>();
            var origins = new List<TreeOrigin>();
            const int n = 256;
            for (int r = 0; r < n; r++)
                for (int c = 0; c < n; c++)
                {
                    float x = (c + 0.5f - n/2)*56, z = (r + 0.5f - n/2)*56;
                    var p = context.CS2ToReal(new Cs2HorizontalCoordinate(x, z));
                    byte land = cover.ClassAt(p.LatitudeDegrees, p.LongitudeDegrees);
                    uint seed = TreeScatter.Mix((uint)(r*n+c));
                    bool town = land == WorldCover.BuiltUp;
                    if (!town && land != WorldCover.TreeCover && land != WorldCover.Mangroves) continue;
                    if (land != WorldCover.Mangroves && seed / 4294967296d >= zone.TreeCoverKeep * (town ? 0.15 : 1)) continue;
                    xs.Add(x); zs.Add(z); seeds.Add(seed);
                    origins.Add(town && zone.HasAridBlend ? TreeOrigin.Town : TreeOrigin.TreeCover);
                }
            var spots = new TreesPlan(xs.ToArray(), zs.ToArray(), seeds.ToArray(), origins.ToArray(), zone.AllowsPalms(lat));
            var trees = spots.WithClasses(SpeciesMix.Classes(spots, 17, forest, CancellationToken.None), 17, zone);
            return string.Join(" / ", Enumerable.Range(0, trees.Count).GroupBy(i => trees.Species(i, species))
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(5).Select(g => $"{species[g.Key].Name} {100d*g.Count()/trees.Count:F1}%"));
        }

        public static async Task<int> Run(string[] args)
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            using var downloads = args[0] == "record-biomes" ? new DownloadedSourceData(args[1]) { RefreshOldAnswers = false } : null;
            var source = new Sources();
            foreach (string folder in args.Skip(2)) source.Items.Add(new RecordedSourceData(folder));
            source.Items.Add((ISourceData?)downloads ?? new RecordedSourceData(args[1]));
            if (args[0] == "biome-imports") return await CheckImports(source);
            int missing = 0;
            Console.WriteLine("Place,Lat,Lon,Expected,Code,Ratio,Bare,Shrub,Grass,Trees,Crops,Built,Group,Set,Dry,Median,Relief,TopFive,Rule");
            foreach (string line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "biomes.csv")).Skip(1))
            {
                string[] fields = line.Split(',');
                double lat = double.Parse(fields[1]), lon = double.Parse(fields[2]);
                var centre = new Wgs84Coordinate(lat, lon);
                var context = new MapCoordinateContext(centre, new MapGeometryProfile(14336, 14336, 14336, 14336));
                try
                {
                    var report = new List<ReportEntry>();
                    var rain = await ClimateLayer.PlanAsync(centre, source, report, new List<string>(), CancellationToken.None);
                    var cover = await WorldCover.ReadAsync(context, source, null, CancellationToken.None);
                    if (rain == null) throw new InvalidDataException(report.Last().Reason);
                    var land = LandShares.Measure(context, cover) ?? throw new InvalidDataException("No land cover");
                    var zone = Biome.Choose(context, rain, land, out string rule);
                    var temperatures = rain.Months.Select(m => m.TemperatureCelsius).ToArray();
                    var mm = rain.Months.Select(m => m.PrecipitationMillimetres).ToArray();
                    double ratio = TreeClimate.DryLimitRatio(temperatures, mm, lat);
                    string shares = string.Join(",", new[] {land.Bare, land.Shrub, land.Grass, land.Trees, land.Crops, land.Built}
                        .Select(x => (100 * x).ToString("F3")));
                    TerrainPlan? terrain = null;
                    var heights = new List<float>();
                    if (zone.Group == ClimateGroup.TemperateContinental)
                    {
                        terrain = await TerrainLayer.PlanAsync(new ImportRequest(lat, lon, new[] {Layer.Terrain}, 14336), context, source, null, report, CancellationToken.None);
                        if (terrain == null) throw new InvalidDataException(report.Last().Reason);
                        for (int r = 0; r < terrain.Resolution; r += 8)
                            for (int c = 0; c < terrain.Resolution; c += 8) heights.Add(terrain.HeightMetres(r, c));
                        heights.Sort();
                    }
                    double median = terrain == null ? 0 : heights[heights.Count/2];
                    double relief = terrain == null ? 0 : heights[heights.Count*19/20] - heights[heights.Count/20];
                    var set = TerrainSets.For(zone, lat, lon, median, relief);
                    bool dry = zone.DryGround;
                    Console.WriteLine($"{line},{KoppenGeiger.Symbol(zone.Code)},{ratio:F4},{shares},{zone.Group},{set},{dry},{median:F0},{relief:F0},{Top(zone, context, cover, terrain)},\"{rule}\"");
                }
                catch (Exception ex) { Console.Error.WriteLine(fields[0] + " " + ex.Message); missing++; }
            }
            return missing == 0 ? 0 : 1;
        }
    }
}
