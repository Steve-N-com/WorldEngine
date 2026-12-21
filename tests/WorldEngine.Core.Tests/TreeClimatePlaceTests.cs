using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Tree species that fit the region (ticket #68), through the plan seam on the four recorded
    /// places: each gets its Köppen-Geiger zone and region, the report names them and the mix,
    /// and the mixes differ in the ways the weight table says. A synthetic boreal request
    /// (Innsbruck forced to Dfc) and a synthetic arid one (Davis forced to BWh) behave as the
    /// table says. Same request, same species; tree counts change only by the arid thinning.
    /// </summary>
    internal static class TreeClimatePlaceTests
    {
        private static readonly IReadOnlyList<TreeSpeciesInfo> Species = TreeSpeciesInfo.BaseGame;

        public static async Task<int> Run()
        {
            int checks = 0;
            checks += TheZoneMapIsReadable();
            Mix? innsbruck = await PlanMix(TestPlaces.Innsbruck, "Dfb", "temperate continental", "Europe");
            Mix? davis = await PlanMix(TestPlaces.Davis, "Csa", "Mediterranean", "North America");
            Mix? sanFrancisco = await PlanMix(TestPlaces.SanFrancisco, "Csb", "Mediterranean 60% with temperate oceanic 40%", "North America");
            Mix? amsterdam = await PlanMix(TestPlaces.Amsterdam, "Cfb", "temperate oceanic", "Europe");
            if (innsbruck == null || davis == null || sanFrancisco == null || amsterdam == null) return checks;
            checks += 4 * 2;

            // Innsbruck: an Alpine valley; conifers lead, the European spruce most, EU_ broadleaf over NA_.
            Check(innsbruck.ClassShare(TreeClass.Conifer) > 0.4, "Innsbruck is mostly conifers: " + innsbruck);
            Check(innsbruck["EuropeanSpruce01"] > innsbruck["SpruceTree01"] && innsbruck["EuropeanSpruce01"] > innsbruck["PineTree01"], "the European spruce leads Innsbruck's conifers: " + innsbruck);
            Check(innsbruck.Region(TreeRegion.Europe) > 2 * innsbruck.Region(TreeRegion.NorthAmerica), "Innsbruck favours EU_ species: " + innsbruck);
            // Davis: Mediterranean North America; valley oaks lead, hardly any spruce or birch.
            Check(davis.Top == "OakTree01" && davis["OakTree01"] > 0.3, "oak leads Davis: " + davis);
            Check(davis["SpruceTree01"] + davis["EuropeanSpruce01"] + davis["BirchTree01"] < 0.04, "Davis has hardly any spruce or birch: " + davis);
            Check(davis.Region(TreeRegion.NorthAmerica) > 2 * davis.Region(TreeRegion.Europe), "Davis favours NA_ species: " + davis);
            // San Francisco: Mediterranean with oceanic summers; oak still leads but less than in Davis,
            // and the cooler, wetter coast brings in spruce, birch and alder.
            Check(sanFrancisco.Top == "OakTree01" && sanFrancisco["OakTree01"] < davis["OakTree01"] - 0.08, "oak leads San Francisco, less than Davis: " + sanFrancisco);
            Check(sanFrancisco["SpruceTree01"] + sanFrancisco["BirchTree01"] + sanFrancisco["EU_AlderTree01"] > 2 * (davis["SpruceTree01"] + davis["BirchTree01"] + davis["EU_AlderTree01"]),
                "San Francisco has more spruce, birch and alder than Davis: " + sanFrancisco + " against " + davis);
            // Amsterdam: oceanic Europe; EU_ alder, chestnut and poplar well represented, NA_ species rare.
            Check(amsterdam["EU_AlderTree01"] + amsterdam["EU_ChestnutTree01"] + amsterdam["EU_PoplarTree01"]
                > 3 * (amsterdam["NA_HickoryTree01"] + amsterdam["NA_LindenTree01"] + amsterdam["NA_LondonPlaneTree01"]), "Amsterdam favours EU_ broadleaf: " + amsterdam);
            Check(amsterdam.ClassShare(TreeClass.Conifer) < innsbruck.ClassShare(TreeClass.Conifer) - 0.2, "Amsterdam has far fewer conifers than Innsbruck: " + amsterdam);
            checks += 10;

            var all = new[] { ("Innsbruck", innsbruck), ("Davis", davis), ("San Francisco", sanFrancisco), ("Amsterdam", amsterdam) };
            foreach (var (nameA, a) in all)
                foreach (var (nameB, b) in all)
                    if (string.CompareOrdinal(nameA, nameB) < 0)
                    {
                        double distance = a.Distance(b);
                        Check(distance > 0.08, nameA + " and " + nameB + " get different mixes: share distance " + distance.ToString("0.000"));
                        checks++;
                    }

            checks += await ASyntheticBorealPlaceGetsBirchAndSpruce(innsbruck);
            checks += await ASyntheticAridPlaceIsSparseWithMoreBushes(davis);
            checks += await TheSameRequestGivesTheSameMix(amsterdam);
            Console.WriteLine("Tree climate place tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int TheZoneMapIsReadable()
        {
            Check(KoppenGeiger.Symbol(KoppenGeiger.CodeAt(47.27, 11.40)) == "Dfb", "Innsbruck's cell is Dfb");
            Check(KoppenGeiger.CodeAt(0, -30) == 0, "the mid-Atlantic is sea");
            Check(KoppenGeiger.Symbol(KoppenGeiger.CodeAt(-3.1, -60.0)) == "Af", "Manaus is tropical rainforest");
            Check(KoppenGeiger.Symbol(KoppenGeiger.CodeAt(23.4, 25.0))[0] == 'B', "the Sahara is arid");
            Check(TreeClimate.RegionOf(52.4, 4.9) == TreeRegion.Europe && TreeClimate.RegionOf(38.5, -121.7) == TreeRegion.NorthAmerica
                && TreeClimate.RegionOf(-33.9, 151.2) == TreeRegion.Other, "the region boxes place Amsterdam, Davis and Sydney");
            return 5;
        }

        private static async Task<int> ASyntheticBorealPlaceGetsBirchAndSpruce(Mix innsbruck)
        {
            Mix? boreal = await PlanMix(TestPlaces.Innsbruck, "Dfc", "boreal or alpine", "Europe", forceZone: 27);
            if (boreal == null) return 0;
            // Innsbruck's mountainsides are already near the conifer ceiling, so the rise shows mostly on the valley floor.
            Check(boreal.ClassShare(TreeClass.Conifer) > innsbruck.ClassShare(TreeClass.Conifer) + 0.03, "boreal raises the conifer share: " + boreal + " against " + innsbruck);
            double birchShareOfBroadleaf(Mix m) => m["BirchTree01"] / m.ClassShare(TreeClass.Broadleaf);
            Check(birchShareOfBroadleaf(boreal) > 0.35 && birchShareOfBroadleaf(boreal) > 2 * birchShareOfBroadleaf(innsbruck), "birch leads the boreal broadleaf: " + boreal);
            Check(boreal["OakTree01"] < 0.02 && boreal["NA_LondonPlaneTree01"] < 0.01, "hardly any oak or plane in the boreal forest: " + boreal);
            Check(boreal.Count == innsbruck.Count, "the boreal zone changes no tree count: " + boreal.Count + " against " + innsbruck.Count);
            return 4 + 2;
        }

        private static async Task<int> ASyntheticAridPlaceIsSparseWithMoreBushes(Mix davis)
        {
            Mix? arid = await PlanMix(TestPlaces.Davis, "BWh", "arid", "North America", forceZone: 4);
            if (arid == null) return 0;
            Check(arid.ClassShare(TreeClass.Bush) > 0.2 && arid.ClassShare(TreeClass.Bush) > 3 * davis.ClassShare(TreeClass.Bush), "arid places get many more bushes: " + arid + " against " + davis);
            // Since the arid blend (6b10f60f, beta.6) an arid zone files its built-up land's trees as Town; Davis, without the
            // blend, files them as TreeCover. Both are thinned by the same share, so compare the two together.
            int coverBefore = davis.ByOrigin(TreeOrigin.TreeCover) + davis.ByOrigin(TreeOrigin.Town);
            int coverAfter = arid.ByOrigin(TreeOrigin.TreeCover) + arid.ByOrigin(TreeOrigin.Town);
            double kept = coverAfter / (double)coverBefore;
            Check(arid.ByOrigin(TreeOrigin.Town) > 0 && davis.ByOrigin(TreeOrigin.Town) == 0, "the arid blend files town trees as Town, Davis as tree cover: "
                + arid.ByOrigin(TreeOrigin.Town) + " and " + davis.ByOrigin(TreeOrigin.Town));
            Check(kept > 0.45 && kept < 0.55, "arid places keep about half the tree-cover and town trees: " + coverAfter + " of " + coverBefore);
            // A dropped tree-cover spot inside a park or orchard becomes that park's or orchard's tree.
            int plantedBefore = davis.ByOrigin(TreeOrigin.Park) + davis.ByOrigin(TreeOrigin.Orchard), plantedAfter = arid.ByOrigin(TreeOrigin.Park) + arid.ByOrigin(TreeOrigin.Orchard);
            Check(plantedAfter >= plantedBefore && arid.Count < davis.Count, "parks and orchards lose no tree; the map has fewer trees: " + arid.Count + " against " + davis.Count);
            ReportEntry? thinned = arid.Report.Entries.SingleOrDefault(e => e.Feature == "Tree-cover spots in a dry climate");
            Check(thinned != null && thinned.Outcome == Outcome.Skipped && thinned.Reason.Contains("BWh") && thinned.Reason.Contains("50%"),
                "the report names the dry-climate thinning: " + string.Join("; ", arid.Report.Entries.Select(e => e.Feature + ": " + e.Reason)));
            Check(davis.Report.Entries.All(e => e.Feature != "Tree-cover spots in a dry climate"), "Davis itself is not thinned");
            // Spots are counted before the 85% gap share and the keep-clear areas, so the thinned spots exceed the lost trees.
            int lost = davis.Count - arid.Count;
            Check(thinned!.Count >= lost && thinned.Count < 1.5 * lost / TreeScatter.TreeCoverShare, "the thinned count matches the lost trees: " + thinned.Count + " spots, " + lost + " trees");
            return 7 + 2;
        }

        private static async Task<int> TheSameRequestGivesTheSameMix(Mix amsterdam)
        {
            Mix? again = await PlanMix(TestPlaces.Amsterdam, "Cfb", "temperate oceanic", "Europe");
            if (again == null) return 0;
            bool same = again.Count == amsterdam.Count && again.Notes.SequenceEqual(amsterdam.Notes);
            for (int i = 0; same && i < again.Count; i++)
                same = again.Trees.Species(i, Species) == amsterdam.Trees.Species(i, Species) && again.Trees.Class(i) == amsterdam.Trees.Class(i);
            Check(same, "planning Amsterdam twice gives every tree the same species and the same report notes");
            return 1 + 2;
        }

        /// <summary>Plans a place's trees (with terrain and water) and checks the report names the zone, group and region.</summary>
        private static async Task<Mix?> PlanMix(TestPlace place, string zone, string group, string region, int? forceZone = null)
        {
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null) return null;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Trees }, place.MapSizeMetres)
            {
                TreeSpecies = Species, ForceClimateZone = forceZone
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            TreesPlan trees = result.Plan.Trees ?? throw new Exception(place.Name + " has no tree plan: " + TreesPlaceTests.Reasons(result));
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Trees);
            string climate = report.Notes.FirstOrDefault(n => n.StartsWith("Climate: ")) ?? "";
            string mixNote = report.Notes.FirstOrDefault(n => n.StartsWith("Species mix: ")) ?? "";
            Console.WriteLine("  " + place.Name + (forceZone != null ? " (zone forced)" : "") + ": " + climate + "\n    " + mixNote);
            Check(climate.Contains("Köppen " + zone + " ") && climate.Contains(": " + group + ", " + region), place.Name + "'s report names its zone, group and region: " + climate);
            var mix = new Mix(trees, report);
            Check(mixNote.StartsWith("Species mix: " + mix.Top + " "), place.Name + "'s report names the mix, leading species first: " + mixNote);
            return mix;
        }

        /// <summary>Each species' share of the plan's trees outside orchards, counted with the base game's list.</summary>
        private sealed class Mix
        {
            private readonly double[] _shares;

            public Mix(TreesPlan trees, LayerReport report)
            {
                Trees = trees;
                Report = report;
                var counts = new int[Species.Count];
                int n = 0;
                for (int i = 0; i < trees.Count; i++)
                    if (trees.Origin(i) != TreeOrigin.Orchard) { counts[trees.Species(i, Species)]++; n++; }
                _shares = counts.Select(c => c / (double)Math.Max(1, n)).ToArray();
            }

            public TreesPlan Trees { get; }
            public LayerReport Report { get; }
            public IReadOnlyList<string> Notes => Report.Notes;
            public int Count => Trees.Count;

            public double this[string name] => _shares[Species.Select((s, k) => (s, k)).Single(p => p.s.Name == name).k];

            public string Top => Species[Array.IndexOf(_shares, _shares.Max())].Name;

            public double ClassShare(TreeClass kind) => Enumerable.Range(0, Species.Count).Where(k => Species[k].Class == kind).Sum(k => _shares[k]);

            public double Region(TreeRegion region) => Enumerable.Range(0, Species.Count).Where(k => Species[k].Region == region).Sum(k => _shares[k]);

            public int ByOrigin(TreeOrigin origin) => Enumerable.Range(0, Trees.Count).Count(i => Trees.Origin(i) == origin);

            /// <summary>Half the sum of share differences: 0 for the same mix, 1 for mixes with no species in common.</summary>
            public double Distance(Mix other) => _shares.Zip(other._shares, (a, b) => Math.Abs(a - b)).Sum() / 2;

            public override string ToString() => string.Join(", ", Enumerable.Range(0, Species.Count).OrderByDescending(k => _shares[k])
                .Select(k => Species[k].Name + " " + (_shares[k] * 100).ToString("0.0")));
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
