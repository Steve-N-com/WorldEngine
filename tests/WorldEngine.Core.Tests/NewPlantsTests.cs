using System;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The plants of the game's update of 2 December 2026 (names read from the game's Environment
    /// pack): each is sorted into a kind, and weighs next to nothing where it does not grow. Before,
    /// a name the tables did not know weighed 1 in every climate.
    /// </summary>
    internal static class NewPlantsTests
    {
        // Köppen-Geiger codes (Beck et al.): 1 Af tropical rainforest, 4 BWh hot desert, 8 Csa hot-summer Mediterranean, 26 Dfb warm-summer continental.
        private const int Tropical = 1, Desert = 4, Mediterranean = 8, Continental = 26;

        public static int Run()
        {
            int checks = 0;
            // The trial switches of 2026-12-03 change nothing until they are set.
            double before = TreeClimate.For(1, TreeRegion.Other).ConiferOdds;
            TreeClimate.Tuned = true;
            try { Check(TreeClimate.For(1, TreeRegion.Other).ConiferOdds < before / 5 && TreeClimate.For(27, TreeRegion.Europe).ConiferOdds == 2.5, "tuned: tropical hills keep to broadleaf and palm, other zones are as before"); checks++; }
            finally { TreeClimate.Tuned = false; }
            Check(TreeClimate.For(1, TreeRegion.Other).ConiferOdds == before, "untuned: as before"); checks++;
            Check(WorldEngine.Core.Import.MapTheme.For(38.54, -121.74) == "NA" && WorldEngine.Core.Import.MapTheme.For(22.2, -159.5) == "NA" && WorldEngine.Core.Import.MapTheme.For(-23.5, -46.6) == "NA", "the Americas and Hawaii take the North American theme"); checks++;
            Check(WorldEngine.Core.Import.MapTheme.For(46.55, 7.89) == "EU" && WorldEngine.Core.Import.MapTheme.For(-32.9, 151.7) == "EU" && WorldEngine.Core.Import.MapTheme.For(35.7, 139.7) == "EU", "everywhere else takes the European theme"); checks++;
            var (wx, wz) = WorldEngine.Core.Import.ClimatePlan.WindTowards(90);
            Check(Math.Abs(wx + 1) < 1e-9 && Math.Abs(wz) < 1e-9, "wind from the east blows to the west"); checks++;
            (wx, wz) = WorldEngine.Core.Import.ClimatePlan.WindTowards(0);
            Check(Math.Abs(wx) < 1e-9 && Math.Abs(wz + 1) < 1e-9, "wind from the north blows to the south"); checks++;
            using (var json = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"properties\":{\"parameter\":{\"WD10M\":{\"JAN\":63.0,\"ANN\":66.4}}},\"parameters\":{\"WD10M\":{\"units\":\"Degrees\"}}}")))
            { Check(WorldEngine.Core.Import.ClimateLayer.ReadWind(json) == 66.4, "wind: the yearly direction is read"); checks++; }
            using (var json = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"properties\":{\"parameter\":{\"WD10M\":{\"ANN\":-999.0}}}}")))
            { Check(WorldEngine.Core.Import.ClimateLayer.ReadWind(json) == null, "wind: the source's fill value is no direction"); checks++; }
            Check(WorldEngine.Core.Import.WaterLook.For("Af") == WorldEngine.Core.Import.WaterLook.Tropical && WorldEngine.Core.Import.WaterLook.For("ET") == WorldEngine.Core.Import.WaterLook.Cold
                && WorldEngine.Core.Import.WaterLook.For("Csa") == null && WorldEngine.Core.Import.WaterLook.For("Dfb") == null && WorldEngine.Core.Import.WaterLook.For("") == null,
                "water look: turquoise in the tropics, fjord water in polar and alpine climates, the map's own elsewhere"); checks++;
            Check(WorldEngine.Core.Import.WaterLook.ColourFor(WorldEngine.Core.Import.WaterLook.Tropical) is (float wr, float wg, float wb) && Math.Abs(wr - 0.2588f) < 1e-3 && Math.Abs(wg - 0.6784f) < 1e-3 && Math.Abs(wb - 0.7176f) < 1e-3
                && WorldEngine.Core.Import.WaterLook.ColourFor(WorldEngine.Core.Import.WaterLook.Cold) == null, "water look: the tropical copy carries the owner's colour, the cold look is stock"); checks++;
            Check(new[] { "blue", "river", "glacial" }.All(n => WorldEngine.Core.Import.WaterLook.TrialValues(n) is WorldEngine.Core.Import.WaterLookValues v && v.BasePrefab.EndsWith("WaterRenderSettings") && v.AbsorptionDistance > 0f)
                && WorldEngine.Core.Import.WaterLook.TrialValues(null) == null && WorldEngine.Core.Import.WaterLook.TrialValues("off") == null, "water look: the three looks on trial have values and nothing else is a trial");
            Check(WorldEngine.Core.Import.WaterLook.Choose("Af", true, 0, 0) == "tropical" && WorldEngine.Core.Import.WaterLook.Choose("Csa", true, 0.1, 0) == "blue"
                && WorldEngine.Core.Import.WaterLook.Choose("Csb", true, 0, 0) == null && WorldEngine.Core.Import.WaterLook.Choose("Cfa", true, 0.05, 0) == null,
                "water look: turquoise on tropical coasts, deep blue on hot-summer Mediterranean coasts, the map's own on other coasts");
            Check(WorldEngine.Core.Import.WaterLook.Choose("ET", false, 0.001, 0) == "glacial" && WorldEngine.Core.Import.WaterLook.Choose("ET", true, 0, 0) == "fjord",
                "water look: glacial inland and fjord by the sea in polar and alpine climates");
            Check(WorldEngine.Core.Import.WaterLook.Choose("Cfa", false, 0.07, 0.01) == "river" && WorldEngine.Core.Import.WaterLook.Choose("Csa", false, 0.002, 0) == null
                && WorldEngine.Core.Import.WaterLook.Choose("Dfb", false, 0.03, 0.2) == null && WorldEngine.Core.Import.WaterLook.Choose("", true, 0, 0) == null,
                "water look: murky only where large rivers are the main water and there is no sea");
            Check(WorldEngine.Core.Ground.GroundPaintTable.For(WorldEngine.Core.Ground.GroundClass.Town, WorldEngine.Core.Ground.TerrainSet.Arid) == null, "built-up land is not painted unless the trial sets a paint"); checks++;
            WorldEngine.Core.Ground.GroundPaintTable.AridTown = new WorldEngine.Core.Ground.GroundPaint(3, 150);
            try { Check(WorldEngine.Core.Ground.GroundPaintTable.For(WorldEngine.Core.Ground.GroundClass.Town, WorldEngine.Core.Ground.TerrainSet.Arid)!.Slot == 3
                && WorldEngine.Core.Ground.GroundPaintTable.For(WorldEngine.Core.Ground.GroundClass.Town, WorldEngine.Core.Ground.TerrainSet.Temperate) == null, "the trial paints built-up land on the arid set only"); checks++; }
            finally { WorldEngine.Core.Ground.GroundPaintTable.AridTown = null; }
            Check(Species("SaguaroCactusTree01", 9).Genus == TreeGenus.Cactus && Species("BarrelCactusBush01", 1).Genus == TreeGenus.Cactus
                && Species("PricklyPearBush01", 2).Genus == TreeGenus.Cactus, "cacti are cacti, tree or bush"); checks++;
            Check(Species("AgaveBush02", 1).Genus == TreeGenus.Succulent && Species("YuccaTree01", 6).Genus == TreeGenus.Succulent, "agave and yucca are succulents"); checks++;
            Check(Species("CoconutPalmTree01", 15).Class == TreeClass.Palm && Species("SylvesterPalmTree01", 12).Genus == TreeGenus.Palm, "palms are palms"); checks++;
            Check(Species("CherryBlossomTree02", 8).Class == TreeClass.Broadleaf && Species("CherryBlossomTree02", 8).Genus == TreeGenus.Cherry, "a cherry blossom is a park tree, not an orchard's"); checks++;
            Check(Species("OliveTree01", 7).Class == TreeClass.Fruit && Species("OliveTree01", 7).Genus == TreeGenus.Olive, "olives grow in orchards"); checks++;
            Check(Species("StonePineTree01", 18).Class == TreeClass.Conifer && Species("StonePineTree01", 18).Genus == TreeGenus.StonePine, "a stone pine is not a northern pine"); checks++;
            Check(Species("CypressTree01", 18).Genus == TreeGenus.Cypress && Species("SycamoreMapleTree01", 20).Genus == TreeGenus.Maple
                && Species("BambooTree01", 10).Genus == TreeGenus.Bamboo && Species("GumTree01", 25).Genus == TreeGenus.Eucalyptus
                && Species("FigTree01", 10).Genus == TreeGenus.Fig && Species("CabbageTree01", 8).Genus == TreeGenus.CabbageTree, "the other new trees have their kinds"); checks++;
            Check(Species("OakTree01", 20).Genus == TreeGenus.Oak && Species("PineTree01", 20).Genus == TreeGenus.Pine && Species("EuropeanSpruce01", 20).Genus == TreeGenus.Spruce
                && Species("NA_LondonPlaneTree01", 20).Genus == TreeGenus.Plane && Species("GreenBushWild01", 1).Genus == TreeGenus.Bush
                && Species("FlowerBushWild01", 1).Genus == TreeGenus.FlowerBush && Species("AppleTree01", 6).Class == TreeClass.Fruit, "the trees the game had keep their kinds"); checks++;

            TreeClimate cold = TreeClimate.For(Continental, TreeRegion.Europe), dry = TreeClimate.For(Desert, TreeRegion.NorthAmerica)
                .WithGround(new LandShares(0.8, 0.1, 0, 0, 0, 0.1), 0.4, 33.45, -112.07, out _),
                med = TreeClimate.For(Mediterranean, TreeRegion.Europe), wet = TreeClimate.For(Tropical, TreeRegion.Other);
            foreach (string name in new[] { "SaguaroCactusTree01", "BarrelCactusBush01", "AgaveBush01", "YuccaTree01", "CoconutPalmTree01", "BambooTree01", "GumTree01", "FigTree01", "OliveTree01", "StonePineTree01" })
            {
                Check(cold.Weight(Species(name, 8)) <= 0.1 + 1e-9, name + " does not grow in a continental climate: " + cold.Weight(Species(name, 8))); checks++;
            }
            Check(dry.Weight(Species("SaguaroCactusTree01", 9)) >= 2 && dry.Weight(Species("AgaveBush01", 1)) >= 2, "cacti and agaves grow in the desert"); checks++;
            Check(med.Weight(Species("OliveTree01", 7)) >= 2 && med.Weight(Species("CypressTree01", 18)) >= 2 && med.Weight(Species("StonePineTree01", 18)) >= 2, "olive, cypress and stone pine grow around the Mediterranean"); checks++;
            // Davis (Csa, North America): the trees it had still make the place; the Mediterranean and desert plants are accents.
            TreeClimate davis = TreeClimate.For(Mediterranean, TreeRegion.NorthAmerica);
            double oak = davis.Weight(Species("OakTree01", 15)), plane = davis.Weight(Species("NA_LondonPlaneTree01", 7));
            foreach (string name in new[] { "Cypress01", "StonePine01", "FigTree01", "GumTree01", "CabbageTree01", "Bamboo01", "YuccaTree01", "SaguaroCactus01" })
            {
                Check(davis.Weight(Species(name, 12)) <= oak / 5 && davis.Weight(Species(name, 12)) <= plane / 3, name + " is an accent in Davis: " + davis.Weight(Species(name, 12)) + " against oak " + oak); checks++;
            }
            Check(davis.Weight(Species("Agave01", 2)) <= davis.Weight(Species("GreenBushWild01", 2)) / 5 && davis.Weight(Species("BarrelCactus01", 1)) <= 0.1, "agave and cactus bushes are rare in Davis"); checks++;
            Check(davis.Weight(Species("OliveTree01", 13)) < davis.Weight(Species("AppleTree01", 6)), "Davis orchards are not mostly olives"); checks++;
            Check(wet.Weight(Species("CoconutPalmTree01", 15)) >= 2 && wet.Weight(Species("BambooTree01", 10)) >= 1.5, "palms and bamboo grow in the tropics"); checks++;
            Check(cold.Weight(Species("CherryBlossomTree01", 8)) <= 0.1 && cold.Weight(Species("SycamoreMapleTree01", 20)) >= 1, "maple grows in temperate places; cherry blossom is planted where the map names a cherry, not by climate"); checks++;
            Check(cold.Weight(Species("OakTree01", 20)) > 20 * cold.Weight(Species("SaguaroCactusTree01", 9)), "an oak far outweighs a saguaro there"); checks++;
            // The game's terrain texture sets ("biomes") go by the same climates.
            Check(Ground.TerrainSets.For(cold) == Ground.TerrainSet.Temperate && Ground.TerrainSets.For(dry) == Ground.TerrainSet.Arid
                && Ground.TerrainSets.For(med) == Ground.TerrainSet.Temperate && Ground.TerrainSets.For(wet) == Ground.TerrainSet.Tropical
                && Ground.TerrainSets.For(TreeClimate.For(27, TreeRegion.Europe)) == Ground.TerrainSet.Alpine, "each climate gets its terrain set (Dfc, subarctic: alpine; Mediterranean keeps the temperate one)"); checks++;
            // Yosemite, 2026-12-03: a high mountain place in a continental climate gets the alpine set; a high plain, a low valley and other climates do not.
            Check(Ground.TerrainSets.For(cold, 1900, 1000) == Ground.TerrainSet.Alpine && Ground.TerrainSets.For(cold, 1045, 200) == Ground.TerrainSet.Temperate
                && Ground.TerrainSets.For(cold, 300, 900) == Ground.TerrainSet.Temperate && Ground.TerrainSets.For(med, 1900, 1000) == Ground.TerrainSet.Temperate
                && Ground.TerrainSets.For(dry, 1900, 1000) == Ground.TerrainSet.Arid, "mountain places in a continental climate get the alpine set"); checks++;
            // 2026-12-03: the Mediterranean set only around the Mediterranean Sea (Volos, Monaco, Barcelona), not for Davis or San Francisco.
            Check(Ground.TerrainSets.For(med, 39.36, 22.94, 50, 100) == Ground.TerrainSet.Mediterranean && Ground.TerrainSets.For(med, 43.73, 7.43, 100, 700) == Ground.TerrainSet.Mediterranean
                && Ground.TerrainSets.For(med, 41.39, 2.17, 50, 100) == Ground.TerrainSet.Mediterranean && Ground.TerrainSets.For(med, 38.54, -121.74, 20, 10) == Ground.TerrainSet.Temperate
                && Ground.TerrainSets.For(med, 37.79, -122.41, 50, 200) == Ground.TerrainSet.Temperate && Ground.TerrainSets.For(cold, 45.0, 10.0, 100, 100) == Ground.TerrainSet.Temperate,
                "the Mediterranean set is for Mediterranean climates around the Mediterranean Sea only"); checks++;
            Check(Ground.TerrainSets.PrefabName(Ground.TerrainSet.Temperate) == "DefaultTerrainRenderSettings" && Ground.TerrainSets.PrefabName(Ground.TerrainSet.Tropical) == "DefaultTropicTerrainRenderSettings",
                "the sets carry the game's prefab names"); checks++;
            Check(Ground.GroundPaintTable.For(Ground.GroundClass.DryGrass, Ground.TerrainSet.Arid) == null && Ground.GroundPaintTable.For(Ground.GroundClass.DryGrass, Ground.TerrainSet.Temperate) != null,
                "dry grassland is left to the arid set's own dry ground, and painted elsewhere"); checks++;
            Check(Ground.GroundPaintTable.For(Ground.GroundClass.FarmlandPloughed, Ground.TerrainSet.Alpine) == null && Ground.GroundPaintTable.For(Ground.GroundClass.FarmlandPloughed, Ground.TerrainSet.Temperate) != null,
                "ploughed fields are not painted with the alpine set's gravel"); checks++;
            Check(Ground.GroundPaintTable.For(Ground.GroundClass.Sand, Ground.TerrainSet.Tropical)!.Slot == Ground.GroundPaintTable.SandSlot, "sand is slot 4 in every set"); checks++;
            // 2026-12-05: cool highlands of dry country (the owner: Tusayan, Arizona and a canyon on the Wasatch Plateau came out as
            // linden, hickory and spruce forest). Their own rain makes them the cold dry interior: pine leads, without requiring desert textures.
            {
                double[] Even(double v) => System.Linq.Enumerable.Repeat(v, 12).ToArray();
                TreeClimate tusayan = TreeClimate.For(17, TreeRegion.NorthAmerica).WithRain(Even(11.57), Even(324d / 12), 35.97);
                TreeClimate wasatch = TreeClimate.For(26, TreeRegion.NorthAmerica).WithRain(Even(6.65), Even(349d / 12), 39.13);
                TreeClimate minneapolis = TreeClimate.For(25, TreeRegion.NorthAmerica).WithRain(Even(8), new double[] { 20, 20, 45, 65, 95, 110, 105, 110, 80, 60, 40, 30 }, 44.98);
                TreeClimate yosemite = TreeClimate.For(18, TreeRegion.NorthAmerica).WithRain(Even(10), new double[] { 160, 150, 130, 70, 35, 10, 5, 3, 15, 50, 110, 170 }, 37.74);
                TreeClimate davisRain = TreeClimate.For(8, TreeRegion.NorthAmerica).WithRain(Even(16.5), Even(40), 38.54);
                Check(tusayan.Group == ClimateGroup.ColdSteppe && wasatch.Group == ClimateGroup.ColdSteppe, "Tusayan and the Wasatch Plateau are the cold dry interior: " + tusayan.Describe() + " / " + wasatch.Describe()); checks++;
                Check(Ground.TerrainSets.For(tusayan, 35.97, -112.13, 2000, 700) == Ground.TerrainSet.Temperate && Ground.TerrainSets.For(wasatch, 39.13, -111.26, 2400, 995) == Ground.TerrainSet.Temperate, "dry mountain woodland keeps temperate ground without desert evidence"); checks++;
                Check(minneapolis.Group == ClimateGroup.TemperateContinental && yosemite.Group == ClimateGroup.TemperateContinental && davisRain.Group == ClimateGroup.Mediterranean,
                    "Minneapolis, Yosemite and Davis keep their climate: " + minneapolis.Describe() + " / " + yosemite.Describe()); checks++;
                Check(Ground.TerrainSets.For(yosemite, 1900, 1000) == Ground.TerrainSet.Alpine, "Yosemite keeps the alpine ground"); checks++;
                TreeSpeciesInfo Of(TreeGenus g) => System.Linq.Enumerable.First(TreeSpeciesInfo.BaseGame, x => x.Genus == g && x.Region == TreeRegion.Other);
                Check(tusayan.Weight(Of(TreeGenus.Pine)) > 3 * tusayan.Weight(Of(TreeGenus.Oak)) && tusayan.Weight(Of(TreeGenus.Pine)) > 10 * tusayan.Weight(Of(TreeGenus.Spruce)) && tusayan.TreeCoverKeep <= 0.5, "pine leads there, with next to no spruce, and half the tree cover"); checks++;
                // The sweep of 2026-12-05 (42 places): mild-winter steppe is dry Mediterranean, a Mediterranean place clearly under the dry
                // limit takes a dry share (the owner's choice), cacti grow only in the Americas, eucalyptus leads Australia.
                double[] Curve(double low, double high) => System.Linq.Enumerable.Range(0, 12).Select(m => low + (high - low) * (1 - Math.Cos((m - 0.5) * Math.PI / 6)) / 2).ToArray();
                double[] WinterRain(double total) => new[] { 0.19, 0.17, 0.14, 0.07, 0.03, 0.01, 0.0, 0.0, 0.02, 0.06, 0.13, 0.18 }.Select(x => x * total).ToArray();
                TreeClimate madrid = TreeClimate.For(7, TreeRegion.Europe).WithRain(Curve(4, 24), Even(447d / 12), 40.42, -3.70);
                TreeClimate losAngeles = TreeClimate.For(8, TreeRegion.NorthAmerica).WithRain(Curve(12, 23), Even(332d / 12), 34.05, -118.24);
                TreeClimate ankara = TreeClimate.For(8, TreeRegion.Other).WithRain(Curve(-2, 23), Even(419d / 12), 39.93, 32.86);
                TreeClimate davisDry = TreeClimate.For(8, TreeRegion.NorthAmerica).WithRain(Curve(8, 25), WinterRain(563), 38.54, -121.74);
                TreeClimate cairo = TreeClimate.For(4, TreeRegion.Other).WithRain(Curve(12, 30), Even(5), 30.04, 31.24);
                TreeClimate sydney = TreeClimate.For(14, TreeRegion.Other).WithRain(Curve(14, 24), Even(74), -33.87, 151.21);
                TreeClimate phoenix = TreeClimate.For(4, TreeRegion.NorthAmerica).WithRain(Curve(11, 34), Even(21), 33.45, -112.07)
                    .WithGround(new LandShares(0.17, 0.03, 0.02, 0.07, 0.01, 0.70), 0.48, 33.45, -112.07, out _);
                TreeClimate irvine = TreeClimate.For(6, TreeRegion.NorthAmerica).WithRain(Curve(14, 21), WinterRain(341), 33.685697, -117.825981);
                TreeClimate clearlyDry = TreeClimate.For(6, TreeRegion.NorthAmerica).WithRain(Curve(14, 21), WinterRain(230), 33.685697, -117.825981);
                TreeClimate inland = TreeClimate.For(6, TreeRegion.NorthAmerica).WithRain(Curve(14, 21), WinterRain(341), 33.45, -112.07);
                Check(irvine.MildDryCoast && irvine.Code == 6 && irvine.TreeCoverKeep == losAngeles.TreeCoverKeep
                    && Ground.TerrainSets.For(irvine, 33.685697, -117.825981, 50, 200) == Ground.TerrainSet.Temperate,
                    "Irvine uses the Los Angeles blend and ground set while retaining its mapped climate code"); checks++;
                Check(clearlyDry.MildDryCoast && !inland.MildDryCoast && Ground.TerrainSets.For(phoenix) == Ground.TerrainSet.Arid,
                    "a dry year alone does not turn the mild coast into inland desert"); checks++;
                Check(madrid.Group == ClimateGroup.Mediterranean && madrid.TreeCoverKeep < 1 && madrid.Weight(Of(TreeGenus.Pine)) > madrid.Weight(Of(TreeGenus.Oak)), "Madrid is Mediterranean with the dry interior: " + madrid.Describe()); checks++;
                Check(losAngeles.Group == ClimateGroup.Mediterranean && losAngeles.TreeCoverKeep < 0.8 && ankara.Group == ClimateGroup.Mediterranean && ankara.TreeCoverKeep < 0.9 && ankara.TreeCoverKeep > losAngeles.TreeCoverKeep,
                    "Los Angeles and Ankara take a dry share: " + losAngeles.Describe() + " / " + ankara.Describe()); checks++;
                Check(davisDry.TreeCoverKeep == 1 && davisDry.Describe() == TreeClimate.For(8, TreeRegion.NorthAmerica).Describe(), "Davis is left as it was: " + davisDry.Describe()); checks++;
                TreeSpeciesInfo cactus = new TreeSpeciesInfo("Cactus01", 6f), eucalyptus = new TreeSpeciesInfo("EucalyptusTree01", 20f);
                if (cactus.Genus == TreeGenus.Cactus && eucalyptus.Genus == TreeGenus.Eucalyptus)
                {
                    Check(cairo.Weight(cactus) < 0.1 * phoenix.Weight(cactus), "Cairo has next to no cactus, Phoenix has"); checks++;
                    Check(sydney.Weight(eucalyptus) > 3 * sydney.Weight(Of(TreeGenus.Oak)) && cairo.Weight(eucalyptus) < 2, "eucalyptus leads Sydney"); checks++;
                }
                else throw new Exception("FAIL  the test names for cactus and eucalyptus are not read as those families: " + cactus.Genus + ", " + eucalyptus.Genus);
                // Give town and wild spots the same coordinates, seeds and species. Only the town should get the accent palette.
                var testBushes = new[] { Species("BarrelCactus01", 1), Species("AgaveBush01", 1), Species("GreenBushWild01", 1) };
                int PickAccents(TreeOrigin origin)
                {
                    int[] spots = Enumerable.Range(0, 400).ToArray();
                    var trees = new TreesPlan(spots.Select(i => (float)(i * 17)).ToArray(), spots.Select(i => (float)(i * 13)).ToArray(),
                        spots.Select(i => (uint)i).ToArray(), Enumerable.Repeat(origin, spots.Length).ToArray(), false)
                        .WithClasses(Enumerable.Repeat(TreeClass.Bush, spots.Length).ToArray(), 17, phoenix);
                    return spots.Count(i => trees.Species(i, testBushes) < 2);
                }
                int townAccents = PickAccents(TreeOrigin.Town), wildAccents = PickAccents(TreeOrigin.TreeCover);
                Check(townAccents < 140 && wildAccents > 200,
                    "cactus and agave are accents in town and remain common in wild desert: " + townAccents + " / " + wildAccents); checks++;
                Check(TreeClimate.For(7, TreeRegion.NorthAmerica).Group == ClimateGroup.ColdSteppe && TreeClimate.For(4, TreeRegion.NorthAmerica).Group == ClimateGroup.Arid, "cold steppe (BSk) is the cold dry interior, hot desert stays arid"); checks++;
            }
            Console.WriteLine("New plants tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static TreeSpeciesInfo Species(string name, float height) => new TreeSpeciesInfo(name, height);

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new InvalidOperationException("New plants: " + what);
        }
    }
}
