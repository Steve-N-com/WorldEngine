using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Trees
{
    // Fractions of land, excluding open water and missing pixels. Sample equal areas
    // in map space so a harbour or a latitude change cannot dilute the evidence.
    internal readonly struct LandShares
    {
        public readonly double Bare, Shrub, Grass, Trees, Crops, Built;
        public LandShares(double bare, double shrub, double grass, double trees, double crops, double built)
        {
            Bare = bare; Shrub = shrub; Grass = grass; Trees = trees; Crops = crops; Built = built;
        }

        public static LandShares? Measure(MapCoordinateContext context, WorldCover? cover)
        {
            if (cover == null) return null;
            const int n = 128;
            var counts = new int[256];
            double step = context.GeometryProfile.Cs2WidthMeters / n;
            for (int row = 0; row < n; row++)
                for (int col = 0; col < n; col++)
                {
                    var p = context.CS2ToReal(new Cs2HorizontalCoordinate((col + 0.5 - n / 2) * step, (row + 0.5 - n / 2) * step));
                    counts[cover.ClassAt(p.LatitudeDegrees, p.LongitudeDegrees)]++;
                }
            double land = n * n - counts[0] - counts[80];
            if (land < n || counts[0] > land) return null;
            return new LandShares(counts[60] / land, counts[20] / land, counts[30] / land,
                (counts[10] + counts[95]) / land, counts[40] / land, counts[50] / land);
        }

        public override string ToString() => FormattableString.Invariant(
            $"WorldCover land: bare/sparse {Bare:P1}, shrub {Shrub:P1}, grass {Grass:P1}, trees {Trees:P1}, crops {Crops:P1}, built {Built:P1}");
    }

    // One read and one decision for both independent Layers, even on a partial download.
    internal sealed class Biome
    {
        public WorldCover? Cover { get; }
        public string Failure { get; }
        public TreeClimate Zone { get; }
        public string Evidence { get; }

        private Biome(WorldCover? cover, string failure, TreeClimate zone, string evidence)
        {
            Cover = cover; Failure = failure; Zone = zone; Evidence = evidence;
        }

        public static async Task<Biome> ReadAsync(ImportRequest request, MapCoordinateContext context, ISourceData source,
            IProgress<string>? progress, ClimatePlan? rain, CancellationToken token)
        {
            WorldCover? cover = null;
            string failure = "";
            try { cover = await WorldCover.ReadAsync(context, source, progress, token).ConfigureAwait(false); }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested)) { failure = ex.Message; }
            if (request.ForceClimateZone is int forced)
                return new Biome(cover, failure, TreeClimate.For(forced, TreeClimate.RegionOf(request.Centre.LatitudeDegrees, request.Centre.LongitudeDegrees)), "Forced climate for testing");
            var zone = Choose(context, rain, LandShares.Measure(context, cover), out string evidence);
            return new Biome(cover, failure, zone, evidence);
        }

        internal static TreeClimate Choose(MapCoordinateContext context, ClimatePlan? rain, LandShares? land, out string evidence)
        {
            var mapped = TreeClimate.ForMap(context);
            var zone = mapped;
            double lat = context.CenterWgs84.LatitudeDegrees, lon = context.CenterWgs84.LongitudeDegrees;
            double? ratio = null;
            if (rain != null)
            {
                var temperatures = rain.Months.Select(m => m.TemperatureCelsius).ToArray();
                var precipitation = rain.Months.Select(m => m.PrecipitationMillimetres).ToArray();
                ratio = TreeClimate.DryLimitRatio(temperatures, precipitation, lat);
                zone = zone.WithRain(temperatures, precipitation, lat, lon);
            }
            zone = zone.WithGround(land, ratio, lat, lon, out string rule, mapped.Source);
            string measured = ratio.HasValue ? FormattableString.Invariant($"{ratio:F3}") : "unavailable";
            evidence = $"Biome: Köppen {KoppenGeiger.Symbol(zone.Code)}, rain/dry limit {measured}, {land?.ToString() ?? "WorldCover unavailable"}; {rule}; {zone.Group}, dry paint {(zone.DryGround ? "on" : "off")}";
            return zone;
        }
    }
}
