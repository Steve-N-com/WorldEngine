using System;
using System.Linq;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Ground;
using WorldEngine.Core.Import;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Tests
{
    internal static class BiomeTests
    {
        public static int Run()
        {
            int checks = 0;
            void Check(bool ok, string message)
            {
                if (!ok) throw new Exception("Biome: " + message);
                checks++;
            }

            // Ratios and land shares rounded from the 14,336 m WorldCover/POWER
            // sweep. Synthetic even rainfall isolates the threshold from seasonality.
            TreeClimate Place(double lat, double lon, double? ratio, LandShares? shares, TerrainSet expected,
                double temperature = 20, double median = 0, double relief = 0)
            {
                var centre = new Wgs84Coordinate(lat, lon);
                var context = MapCoordinateContext.CreateSquare(centre, 14336, 0, 1);
                var rain = ratio == null ? null : new ClimatePlan(centre, "", Enumerable.Range(1, 12)
                    .Select(i => new ClimateMonth(i, temperature, (20 * temperature + 140) * ratio.Value / 12)).ToArray());
                var zone = Biome.Choose(context, rain, shares, out string rule);
                Check(TerrainSets.For(zone, lat, lon, median, relief) == expected, $"{lat}, {lon}: {rule}");
                Check(rule.Contains("Köppen") && rule.Contains("rain/dry limit") && rule.Contains("WorldCover"), rule);
                return zone;
            }

            var harbour = new LandShares(.106, .001, .047, .050, .003, .793);
            var dry = new LandShares(.171, .028, .021, .073, .004, .703);
            var coast = Place(33.77, -118.19, 1.0802, harbour, TerrainSet.Temperate);
            Check(coast.MildDryCoast && coast.DryGround, "Long Beach has mild coastal trees and dry grass");
            Place(34.0522, -118.2437, 1.0802, new LandShares(.014,.013,.030,.103,0,.840), TerrainSet.Temperate);
            var irvine = Place(33.685697, -117.825981, .9943, new LandShares(.016,.015,.120,.173,.006,.664), TerrainSet.Temperate);
            Check(irvine.MildDryCoast && Math.Abs(irvine.TreeCoverKeep - .75) < .001, "Irvine blend");
            foreach (double r in new[] { .799, .801, .999, 1.001 })
                Check(Place(33.77, -118.19, r, harbour, TerrainSet.Temperate).MildDryCoast, "stable coastal blend");
            var phoenix = Place(33.4484, -112.074, .4816, dry, TerrainSet.Arid);
            var dubai = Place(25.2048, 55.2708, .1627, new LandShares(.264,.025,.013,.055,.005,.635), TerrainSet.Arid);
            var vegas = Place(36.1699, -115.1398, .305, new LandShares(.095,.004,.018,.030,0,.852), TerrainSet.Arid);
            Place(38.5449, -121.7405, 1.845, harbour, TerrainSet.Temperate);
            Place(37.7749, -122.4194, 2.292, harbour, TerrainSet.Temperate);
            Place(43.7384, 7.4246, 1.477, harbour, TerrainSet.Mediterranean);
            Place(37.9838, 23.7275, 1.356, harbour, TerrainSet.Mediterranean);
            Place(37.7456, -119.5936, 5.215, harbour, TerrainSet.Alpine, 10, 1064, 1312);
            var tusayan = Place(35.97, -112.13, .8724, new LandShares(.003,.076,.064,.852,0,.006), TerrainSet.Temperate, 11.57);
            var wasatch = Place(39.13, -111.26, 1.2785, new LandShares(.138,.144,.344,.374,0,0), TerrainSet.Temperate, 6.65);
            foreach (var zone in new[] { tusayan, wasatch })
                Check(zone.Group == ClimateGroup.ColdSteppe && zone.TreeCoverKeep <= .5 &&
                    zone.Weight(new TreeSpeciesInfo("PineTree01", 20)) > 10 * zone.Weight(new TreeSpeciesInfo("SpruceTree01", 20)), "dry highland pine woodland");

            var city = new LandShares(.0715,.005,.004,.024,.037,.858);
            var cairo = Place(30.0444, 31.2357, .1197, city, TerrainSet.Arid);
            var scrub = new LandShares(.018,.461,.434,.028,0,.059);
            var alice = Place(-23.698, 133.8807, .3975, scrub, TerrainSet.Arid);
            Place(-23.698, 133.8807, .60, scrub, TerrainSet.Temperate);
            Place(-23.698, 133.8807, .39, new LandShares(.02,.44,.35,.12,.02,.05), TerrainSet.Temperate);
            Place(30.0444, 31.2357, .12, new LandShares(.01,0,0,0,0,.99), TerrainSet.Temperate);
            Place(30.0444, 31.2357, .12, new LandShares(.05,0,.1,.2,.3,.35), TerrainSet.Temperate);
            Place(30.0444, 31.2357, null, city, TerrainSet.Temperate);
            Place(30.0444, 31.2357, .1197, null, TerrainSet.Temperate);
            Place(35.0844, -106.6504, .6757, new LandShares(.181,.045,.061,.058,.01,.645), TerrainSet.Arid, 10);
            Place(39.9334, 32.8597, 1.2, harbour, TerrainSet.Temperate, 1);
            Place(47.2692, 11.4041, 5.33, harbour, TerrainSet.Alpine, 10, 426, 1550);
            var saltLake = Place(40.7608, -111.891, 1.835, harbour, TerrainSet.Temperate, 11, 48, 558);
            Check(saltLake.DryGround, "hot dry continental summers get dry grass");
            var coconut = new TreeSpeciesInfo("CoconutPalmTree01", 20);
            var date = new TreeSpeciesInfo("SylvesterPalmTree01", 12);
            Check(cairo.AllowsPalms(30.0444) && cairo.Weight(date) > cairo.Weight(new TreeSpeciesInfo("OakTree01", 15))
                && cairo.Weight(coconut) == 0 && dubai.Weight(coconut) == 0, "hot deserts have date palms above and below 30 degrees");
            Check(alice.Weight(new TreeSpeciesInfo("GumTree01", 20)) > 10 * alice.Weight(date), "dry Australian scrub keeps eucalyptus");
            var lawn = GroundPaintTable.FromOpenStreetMap("grass", "park");
            Check(lawn == GroundClass.Lawn && GroundPaintTable.For(lawn.Value, TerrainSet.Arid)?.Slot == 1
                && GroundPaintTable.For(lawn.Value, TerrainSet.Temperate) == null, "maintained lawns get green arid paint only");
            Check(GroundPaintTable.FromOpenStreetMap("grass", "scrub") == GroundClass.DryGrass
                && GroundPaintTable.For(GroundClass.FarmlandStubble, TerrainSet.Arid) == null
                && GroundPaintTable.For(GroundClass.FarmlandGreen, TerrainSet.Arid)?.Slot == 1
                && GroundPaintTable.For(GroundClass.Cropland, TerrainSet.Arid)?.Slot == 1, "arid field slots");

            var noRain = Place(33.4484, -112.074, null, dry, TerrainSet.Temperate);
            var noLand = Place(33.4484, -112.074, .48, null, TerrainSet.Temperate);
            Place(33.77, -118.19, null, harbour, TerrainSet.Temperate);
            var saguaro = new TreeSpeciesInfo("SaguaroCactus01", 10);
            var yucca = new TreeSpeciesInfo("YuccaTree01", 11);
            var joshua = new TreeSpeciesInfo("JoshuaTree01", 6);
            Check(phoenix.Weight(saguaro) > 0 && phoenix.Weight(joshua) == 0, "Sonoran plants");
            Check(vegas.Weight(saguaro) == 0 && vegas.Weight(joshua) > 0, "Mojave plants");
            var game = new[] { saguaro, yucca, joshua, new TreeSpeciesInfo("OakTree01", 15) };
            foreach (var zone in new[] { coast, irvine, noRain, noLand, dubai, tusayan, cairo, alice })
            {
                Check(game.Take(3).All(s => zone.Weight(s) == 0), "excluded plants in " + zone.Describe());
                var spots = new TreesPlan(new float[2], new float[2], new uint[] { 1, 2 },
                    new[] { TreeOrigin.Town, TreeOrigin.TreeCover }, false)
                    .WithClasses(new[] { TreeClass.Broadleaf, TreeClass.Bush }, 17, zone);
                Check(spots.Species(0, game) == 3 && spots.Species(1, game) == 3, "town and fallback pools");
            }
            Console.WriteLine($"Biome tests: PASS ({checks} checks)");
            return checks;
        }
    }
}
