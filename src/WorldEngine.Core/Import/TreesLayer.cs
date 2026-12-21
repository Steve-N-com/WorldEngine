using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Places mapped trees first, then scatters the remaining tree budget over ESA WorldCover tree
    /// cover and OpenStreetMap parks and orchards. All trees stay clear of the <see cref="KeepClear"/>
    /// areas; a failed source leaves the other sources' trees.
    /// </summary>
    internal static class TreesLayer
    {
        /// <summary>Cells per side of the park and orchard grid, like the water mask.</summary>
        private const int GreeneryResolution = 2048;

        public static async Task<TreesPlan?> PlanAsync(ImportRequest request, MapCoordinateContext context, ISourceData source,
            IProgress<string>? progress, List<ReportEntry> report, IReadOnlyList<KeepClear> keepClear, CancellationToken token,
            TerrainPlan? terrain = null, List<string>? notes = null, Task<Biome>? biome = null, Task<StreetTrees>? streetTrees = null)
        {
            notes ??= new List<string>();
            var place = await (biome ?? Biome.ReadAsync(request, context, source, progress, null, token)).ConfigureAwait(false);
            WorldCover? cover = place.Cover;
            string coverFailure = place.Failure;
            notes.Add(place.Evidence);

            BuildingFootprints? buildings = null;
            string? footprintGap = null;
            VectorTileGreenery? greenery = null;
            string greeneryFailure = string.Empty;
            try
            {
                WaterLayer.VectorTileSet tiles = await WaterLayer.DownloadTiles(context, source, progress, "Trees", "park and orchard", token).ConfigureAwait(false);
                progress?.Report("Trees: reading parks and orchards");
                if (tiles.Zoom == 14) buildings = new BuildingFootprints(request.Scale);
                else footprintGap = "the vector tiles are too coarse";
                greenery = new VectorTileGreenery(context, tiles.Zoom, GreeneryResolution, buildings);
                for (int k = 0; k < tiles.Count; k++)
                {
                    token.ThrowIfCancellationRequested();
                    byte[] bytes = tiles.Bytes(k);
                    if (bytes.Length == 0) footprintGap ??= "one or more vector tiles are empty";
                    greenery.AddTile(tiles.X(k), tiles.Y(k), bytes);
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                greeneryFailure = ex.Message;
                footprintGap = ex.Message;
                greenery = null;
                buildings = null;
            }

            if (cover == null)
                report.Add(new ReportEntry(Outcome.Skipped, "Tree cover", "the ESA WorldCover download failed (" + coverFailure + ")"));
            if (greenery == null)
                report.Add(new ReportEntry(Outcome.Skipped, "Parks and orchards", "the OpenStreetMap park and orchard download failed (" + greeneryFailure + ")"));

            StreetTrees? mappedSource = null;
            try
            {
                if (streetTrees != null) mappedSource = await streetTrees.ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                report.Add(new ReportEntry(Outcome.Skipped, "Mapped trees", "the OpenStreetMap tree and tree row download failed (" + ex.Message + ")"));
            }
            if (cover == null && greenery == null && (mappedSource == null || mappedSource.Features.Count == 0)) return null;
            if (mappedSource?.Features.Count > 0 && footprintGap != null)
                notes.Add("Mapped trees: some building footprints could not be checked (" + footprintGap + "); other clearance rules still apply.");

            progress?.Report("Trees: scattering trees");
            TreeClimate zone = place.Zone;
            notes.Add("Climate: " + zone.Describe());
            // Dry places keep only part of the tree-cover spots, chosen by a hash of the spot's
            // position, so marginal satellite tree cover does not become forest. A dropped spot in a
            // park or orchard (watered, planted) still gets that park's or orchard's tree.
            double coverKeep = zone.TreeCoverKeep;
            TreeOrigin townOrigin = zone.HasAridBlend ? TreeOrigin.Town : TreeOrigin.TreeCover;
            int dryThinned = 0;
            int townTrees = 0, mangroveTrees = 0;
            // In a mapped park the satellite's tree cover is groves of large trees over lawn, not forest: at a fine spacing only
            // part of those spots keep a tree (the owner, Aldrich Park in Irvine at High, 2026-12-10).
            TreeDensity density = request.TreeDensity;
            double groveKeep = TreeScatter.ParkGroveKeep(TreeScatter.Spacing(density));
            int groveThinned = 0;
            Func<double, double, TreeOrigin?> ground = (x, z) =>
            {
                if (cover != null)
                {
                    Wgs84Coordinate p = context.CS2ToReal(new Cs2HorizontalCoordinate(x, z));
                    byte land = cover.ClassAt(p.LatitudeDegrees, p.LongitudeDegrees);
                    // Mangroves are woods the land cover files under their own class.
                    if (land == WorldCover.Mangroves) { Interlocked.Increment(ref mangroveTrees); return TreeOrigin.TreeCover; }
                    // Built-up land: the land cover names one class per 10 m, so the garden and street trees between buildings are
                    // not in its tree cover (the owner, Isla Mujeres 2026-12-06: a town full of palms came out bare). A share of the
                    // spots there gets a tree; a mapped park or orchard still decides first.
                    if (land == WorldCover.BuiltUp)
                    {
                        TreeOrigin? planted = greenery?.At(x, z);
                        if (planted != null) return planted;
                        double townUnit = SpotUnit(x + 13.7d, z - 7.1d);
                        if (townUnit >= TownTreeShare) return null;
                        // A dry climate thins the town's trees by the same share as the tree cover.
                        if (townUnit >= TownTreeShare * coverKeep) { Interlocked.Increment(ref dryThinned); return null; }
                        Interlocked.Increment(ref townTrees);
                        return townOrigin;
                    }
                    if (land == WorldCover.TreeCover)
                    {
                        if (coverKeep >= 1d || SpotUnit(x, z) < coverKeep)
                        {
                            if (groveKeep < 1d && SpotUnit(x - 5.3d, z + 9.1d) >= groveKeep && greenery?.At(x, z) == TreeOrigin.Park) { Interlocked.Increment(ref groveThinned); return null; }
                            return TreeOrigin.TreeCover;
                        }
                        TreeOrigin? planted = greenery?.At(x, z);
                        if (planted == null) Interlocked.Increment(ref dryThinned);
                        return planted;
                    }
                }
                return greenery?.At(x, z);
            };
            int cap = TreeScatter.Cap(density);
            bool warm = zone.AllowsPalms(context.CenterWgs84.LatitudeDegrees);
            double mapWidth = context.GeometryProfile.Cs2WidthMeters;
            IReadOnlyList<KeepClear> mappedKeepClear = buildings == null ? keepClear
                : keepClear.Append(new KeepClear("buildings", buildings.BlocksMappedTree)).ToArray();
            List<MappedTreeSpot> planted = MappedTreePlanting.Plan(mappedSource?.Features ?? Array.Empty<StreetTrees.Feature>(),
                mapWidth, cap, mappedKeepClear, report, token);
            IReadOnlyList<KeepClear> scatterKeepClear = planted.Count == 0 ? keepClear
                : keepClear.Concat(new[] { MappedTreePlanting.ClearScatterAround(planted) }).ToArray();
            ScatterResult result = TreeScatter.Scatter(mapWidth, TreeScatter.Spacing(density), cap - planted.Count, ground, scatterKeepClear, warm, token);

            if (townTrees + mangroveTrees > 0)
                notes.Add("Tree spots outside the land cover's tree cover (before roads, water and the density cap take theirs): " + Count(townTrees)
                    + " garden and street trees scattered over built-up land (" + (TownTreeShare * coverKeep * 100d).ToString("0", CultureInfo.InvariantCulture) + "% of the spots there), " + Count(mangroveTrees) + " in mangroves");
            progress?.Report("Trees: choosing species");
            var climate = new ForestClimate(context.CenterWgs84.LatitudeDegrees, terrain, context.GeometryProfile.Cs2WidthMeters, zone);
            uint noiseSeed = RequestSeed(context);
            // What OpenStreetMap says about the trees here; without it (no answer, nothing mapped) the climate decides alone.
            MappedTrees? mapped = null;
            if (result.Trees.Count > 0)
            {
                try
                {
                    progress?.Report("Trees: reading types for scattered trees");
                    mapped = await MappedTrees.DownloadAsync(context, source, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
                {
                    report.Add(new ReportEntry(Outcome.Approximated, "Types of scattered trees",
                        "the OpenStreetMap tree types could not be downloaded (" + ex.Message + "); scattered tree types come from the climate"));
                }
            }
            TreesPlan allSpots = result.Trees.WithMappedSpots(planted);
            TreesPlan trees = allSpots.WithClasses(SpeciesMix.Classes(allSpots, noiseSeed, climate, token, mapped), noiseSeed, zone, mapped);
            if (mapped != null)
            {
                int byLeaf = 0, byGenus = 0;
                for (int i = 0; i < trees.Count; i++)
                {
                    if (trees.MappedGenus(i) != null) byGenus++;
                    else if (trees.LeafAt(i, mapped) != MappedLeaf.Unknown) byLeaf++;
                }
                notes.Add("Tree types from OpenStreetMap: " + mapped.Summary() + ". Of " + Count(trees.Count) + " trees, " + Count(byGenus) + " take the genus the map names and "
                    + Count(byLeaf) + " the mapped leaf type (broadleaved or needle trees); the rest come from the climate");
            }
            if (trees.Count > 0) notes.Add("Species mix: " + MixText(trees, request.TreeSpecies ?? TreeSpeciesInfo.BaseGame, zone, token));
            if (dryThinned > 0)
                report.Add(new ReportEntry(Outcome.Skipped, "Tree-cover spots in a dry climate", "the climate is dry (Köppen " + KoppenGeiger.Symbol(zone.Code)
                    + "), where satellite tree cover is mostly sparse, so only " + (coverKeep * 100).ToString("0", CultureInfo.InvariantCulture)
                    + "% of the tree-cover spots get a tree", dryThinned));
            if (groveThinned > 0)
                report.Add(new ReportEntry(Outcome.Skipped, "Tree-cover spots in parks", "the satellite's tree cover inside a mapped park is groves of large trees over lawn, so at this density about "
                    + TreeScatter.ParkGroveTreesPerHectare.ToString("0", CultureInfo.InvariantCulture) + " trees a hectare are kept there", groveThinned));
            Dictionary<TreeOrigin, int> counts = trees.CountByOrigin();
            Add(report, counts, TreeOrigin.TreeCover, "Trees in tree cover", "ESA WorldCover tree cover");
            Add(report, counts, TreeOrigin.Town, "Trees in built-up land", "garden and street trees scattered over ESA WorldCover built-up land");
            Add(report, counts, TreeOrigin.Park, "Trees in parks", "scattered over " + Count(greenery?.Parks ?? 0) + " OpenStreetMap park(s)");
            Add(report, counts, TreeOrigin.Orchard, "Trees in orchards", "planted in " + Count(greenery?.Orchards ?? 0) + " OpenStreetMap orchard(s)");
            for (int k = 0; k < scatterKeepClear.Count; k++)
                if (result.KeptClear[k] > 0)
                    report.Add(new ReportEntry(Outcome.Skipped, k < keepClear.Count ? "Tree spots on " + keepClear[k].What : "Scattered trees near mapped trees",
                        "kept clear of " + scatterKeepClear[k].What, result.KeptClear[k]));
            if (result.Thinned > 0)
                report.Add(new ReportEntry(Outcome.Skipped, "Trees over the density cap", "the " + density + " density places at most "
                    + Count(cap) + " trees; " + Count(result.Candidates) + " scattered spots were thinned evenly across the map to "
                    + Count(result.Trees.Count) + " after reserving " + Count(planted.Count) + " mapped trees",
                    result.Thinned));
            if (trees.Count == 0)
                report.Add(new ReportEntry(Outcome.Skipped, "Trees", "no places for trees were found within the map"));
            return trees;
        }

        /// <summary>Top species shown in the report's species mix.</summary>
        private const int MixShown = 6;

        /// <summary>
        /// "OakTree01 48%, PineTree01 9%, ... (of 16 species; bushes 8%); orchards: 67,570 fruit trees":
        /// each species' share of the trees outside orchards, counted with the list the Mod plants
        /// from; orchards always grow fruit trees and are counted apart.
        /// </summary>
        /// <summary>The share of tree spots on built-up land that get a garden or street tree (less in dry places, by the climate's own share).</summary>
        private const double TownTreeShare = 0.15d;

        private static string MixText(TreesPlan trees, IReadOnlyList<TreeSpeciesInfo> species, TreeClimate zone, CancellationToken token)
        {
            var counts = new int[species.Count];
            int orchards = 0;
            Parallel.For(0, trees.Count, new ParallelOptions { CancellationToken = token }, () => new int[species.Count + 1],
                (i, _, local) => { if (trees.Origin(i) == TreeOrigin.Orchard) local[species.Count]++; else local[trees.Species(i, species)]++; return local; },
                local => { lock (counts) { for (int k = 0; k < counts.Length; k++) counts[k] += local[k]; orchards += local[species.Count]; } });
            double total = trees.Count - orchards;
            if (total == 0) return "orchards only: " + Count(orchards) + " fruit trees";
            string Share(double n) => (n / total * 100).ToString(n / total < 0.01 ? "0.0" : "0", CultureInfo.InvariantCulture) + "%";
            string text = string.Join(", ", Enumerable.Range(0, species.Count).Where(k => counts[k] > 0).OrderByDescending(k => counts[k]).ThenBy(k => k)
                .Take(MixShown).Select(k => species[k].Name + " " + Share(counts[k])));
            int bushes = Enumerable.Range(0, species.Count).Where(k => species[k].Class == TreeClass.Bush).Sum(k => counts[k]);
            text += " (of " + species.Count + " species; bushes " + Share(bushes) + ")";
            if (orchards > 0) text += "; orchards: " + Count(orchards) + " fruit trees";
            if (zone.Group == ClimateGroup.Tropical) text += "; the game has no tropical species, so broadleaf trees stand in";
            return text;
        }

        /// <summary>An even 0-to-1 value from a spot's position, for thinning that does not depend on anything else.</summary>
        private static double SpotUnit(double x, double z)
        {
            long bx = BitConverter.DoubleToInt64Bits(x), bz = BitConverter.DoubleToInt64Bits(z);
            uint h = TreeScatter.Mix((uint)bx ^ TreeScatter.Mix((uint)(bx >> 32) ^ TreeScatter.Mix((uint)bz ^ TreeScatter.Mix((uint)(bz >> 32) ^ 0x2545F491u))));
            return h / 4294967296d;
        }

        private static void Add(List<ReportEntry> report, Dictionary<TreeOrigin, int> counts, TreeOrigin origin, string feature, string reason)
        {
            if (counts.TryGetValue(origin, out int n) && n > 0) report.Add(new ReportEntry(Outcome.Built, feature, reason, n));
        }

        /// <summary>The species fields' seed: follows from where the map is, so the same request gives the same trees.</summary>
        private static uint RequestSeed(MapCoordinateContext context)
        {
            long lat = BitConverter.DoubleToInt64Bits(context.CenterWgs84.LatitudeDegrees), lon = BitConverter.DoubleToInt64Bits(context.CenterWgs84.LongitudeDegrees);
            return TreeScatter.Mix((uint)lat ^ TreeScatter.Mix((uint)(lat >> 32) ^ TreeScatter.Mix((uint)lon ^ TreeScatter.Mix((uint)(lon >> 32)))));
        }

        private static string Count(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
    }
}
