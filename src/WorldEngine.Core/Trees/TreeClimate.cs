using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Geodesy;

namespace WorldEngine.Core.Trees
{
    /// <summary>The climate groups the species weights are written for.</summary>
    public enum ClimateGroup : byte
    {
        Tropical,
        Arid,
        Mediterranean,
        TemperateOceanic,
        TemperateContinental,
        BorealAlpine,
        Polar,
        /// <summary>Cold dry interior: pine and juniper woodland, sagebrush steppe (the Colorado Plateau, the Great Basin, the Anatolian and Central Asian plateaus).</summary>
        ColdSteppe
    }

    /// <summary>
    /// The climate of an Import's place as far as the trees care: its Köppen-Geiger zone (the
    /// commonest zone over the map, from <see cref="KoppenGeiger"/>), the climate group or blend of
    /// two groups that zone stands for, and the region (Europe, North America, other) from a box
    /// table. Holds the one species weight table: each species' weight is its genus' weight in
    /// the climate group times a region factor (a species made for the place's region, by its EU_
    /// or NA_ prefix, counts double; one made for the other region counts 0.4). Weights choose
    /// among species of a class; the class itself still comes from <see cref="ForestClimate"/>
    /// (conifers by latitude, height and slope), whose lean is multiplied by the group's conifer
    /// odds. Arid places also get more bushes and only <see cref="TreeCoverKeep"/> of the tree-cover spots.
    /// </summary>
    public sealed class TreeClimate
    {
        /// <summary>Columns of <see cref="Genera"/> and the per-group rows below, in <see cref="ClimateGroup"/> order.</summary>
        private static readonly string[] GroupNames =
            { "tropical", "arid", "Mediterranean", "temperate oceanic", "temperate continental", "boreal or alpine", "polar", "cold dry interior" };

        /// <summary>
        /// Genus weights per group: Tropical, Arid, Mediterranean, Oceanic, Continental, Boreal/alpine, Polar.
        /// Until the game's update of 2 December 2026 it had no tropical species; tropical places still use the broadleaf set beside the palms, bamboo and figs.
        /// </summary>
        private static readonly Dictionary<TreeGenus, double[]> Genera = new Dictionary<TreeGenus, double[]>
        {
            //                                 Trop  Arid  Med   Ocean Cont  Boreal Polar Steppe (pine leads; cypress and stone pine stand in for juniper and pinyon)
            [TreeGenus.Oak] = new[]          { 1.0,  1.5,  3.0,  2.0,  1.5,  0.1,  0.02,  1.0 },
            [TreeGenus.Birch] = new[]        { 0.1,  0.05, 0.05, 1.0,  1.2,  3.0,  3.0,  0.1 },
            [TreeGenus.Alder] = new[]        { 0.4,  0.2,  0.5,  1.0,  0.6,  0.8,  1.0,  0.2 },
            [TreeGenus.Chestnut] = new[]     { 0.8,  0.2,  0.6,  1.0,  0.6,  0.05, 0.02,  0.02 },
            [TreeGenus.Poplar] = new[]       { 0.8,  0.8,  0.6,  1.0,  1.0,  0.8,  0.1,  1.0 },
            [TreeGenus.Hickory] = new[]      { 0.6,  0.2,  0.1,  0.3,  1.0,  0.05, 0.02,  0.02 },
            [TreeGenus.Linden] = new[]       { 1.0,  0.2,  0.2,  0.8,  1.5,  0.2,  0.02,  0.02 },
            [TreeGenus.Plane] = new[]        { 1.2,  0.3,  0.8,  0.6,  0.3,  0.05, 0.02,  0.05 },
            [TreeGenus.Spruce] = new[]       { 0.05, 0.1,  0.05, 0.6,  1.5,  3.0,  1.0,  0.3 },
            [TreeGenus.Pine] = new[]         { 1.0,  1.5,  1.5,  1.0,  1.0,  1.5,  0.5,  4.0 },
            [TreeGenus.FlowerBush] = new[]   { 1.5,  0.5,  1.0,  1.0,  1.0,  0.6,  0.5,  0.5 },
            [TreeGenus.Bush] = new[]         { 1.5,  1.0,  1.0,  1.0,  1.0,  1.0,  1.0,  1.5 },
            // The plants of the game's update of 2 December 2026. Weights from where each grows (an assumption written
            // down here, not data): without a row a species weighs 1 everywhere, and saguaros stood in Innsbruck's forest.
            // Lowered the same day for Mediterranean climates: Davis filled with cypress, stone pine, olive and agave, and the
            // owner judged the trees do not fit it. They are accents there now, and stronger only in their own region.
            [TreeGenus.Palm] = new[]         { 3.0,  1.0,  0.8,  0.02, 0.01, 0.01, 0.01,  0.01 },
            [TreeGenus.Cactus] = new[]       { 0.05, 3.0,  0.03, 0.01, 0.01, 0.01, 0.01,  0.05 },
            [TreeGenus.Succulent] = new[]    { 0.5,  2.5,  0.08, 0.02, 0.01, 0.01, 0.01,  0.1 },
            [TreeGenus.Bamboo] = new[]       { 2.0,  0.02, 0.03, 0.1,  0.05, 0.01, 0.01,  0.01 },
            [TreeGenus.Eucalyptus] = new[]   { 1.5,  1.0,  0.4,  0.1,  0.02, 0.01, 0.01,  0.01 },
            [TreeGenus.Fig] = new[]          { 2.0,  0.3,  0.5,  0.1,  0.02, 0.01, 0.01,  0.01 },
            [TreeGenus.CabbageTree] = new[]  { 1.0,  0.1,  0.05, 0.1,  0.02, 0.01, 0.01,  0.01 },
            [TreeGenus.Olive] = new[]        { 0.1,  0.6,  1.5,  0.1,  0.02, 0.01, 0.01,  0.02 },
            // (Cherry blossom: next to nothing by climate. In stands it made pink patches across Davis; it is planted where the map names a cherry.)
            [TreeGenus.Cherry] = new[]       { 0.01, 0.01, 0.02, 0.04, 0.04, 0.02, 0.01,  0.01 },
            [TreeGenus.Cypress] = new[]      { 0.2,  0.6,  1.0,  0.2,  0.05, 0.02, 0.01,  0.8 },
            [TreeGenus.StonePine] = new[]    { 0.2,  0.8,  1.0,  0.2,  0.05, 0.01, 0.01,  0.8 },
            [TreeGenus.Maple] = new[]        { 0.05, 0.05, 0.4,  1.5,  1.5,  0.5,  0.02,  0.1 },
        };

        /// <summary>Odds multiplier on <see cref="ForestClimate.ConiferLean"/> per group.</summary>
        private static readonly double[] ConiferOddsByGroup = { 0.3, 1.2, 0.9, 0.8, 1.3, 2.5, 1.5, 2.5 };

        /// <summary>Share of tree-cover and park trees that are bushes, per group (2.5% in temperate forest).</summary>
        private static readonly double[] BushShareByGroup = { 0.04, 0.30, 0.08, 0.025, 0.025, 0.04, 0.30, 0.30 };

        /// <summary>Share of ESA WorldCover tree-cover spots kept, per group: dry places keep half, so marginal cover does not become forest.</summary>
        private static readonly double[] TreeCoverKeepByGroup = { 1, 0.5, 1, 1, 1, 1, 1, 0.5 };

        /// <summary>A species made for the place's region weighs this much more.</summary>
        public const double OwnRegionFactor = 2.0;

        /// <summary>A species made for the other region weighs this much.</summary>
        public const double OtherRegionFactor = 0.4;

        /// <summary>Region boxes: south, north, west, east (degrees), checked in order.</summary>
        private static readonly (double South, double North, double West, double East, TreeRegion Region)[] RegionBoxes =
        {
            (34, 72, -25, 45, TreeRegion.Europe),
            (7, 84, -170, -50, TreeRegion.NorthAmerica),
            (51, 72, -180, -170, TreeRegion.NorthAmerica), // western Aleutians and the Bering coast
        };

        private readonly (ClimateGroup Group, double Share)[] _blend;

        /// <summary>
        /// Biome tuning under trial (experiments.txt "biomes=tuned", 2026-12-03; off until the owner has seen it):
        /// tropical high ground stays broadleaf and palm (pine led the Seychelles' hills at 15% of all trees), and a
        /// tundra zone below <see cref="AlpineTundraLatitude"/> degrees is mountain ground, so it gets the boreal and
        /// alpine weights and bush share (Zermatt: 30% bushes and 16% birch in its forest).
        /// </summary>
        public static bool Tuned;

        /// <summary>Tundra nearer the equator than this is alpine, not arctic.</summary>
        public const double AlpineTundraLatitude = 55d;

        /// <summary>Odds multiplier on the conifer lean in the tropics when <see cref="Tuned"/>.</summary>
        public const double TunedTropicalConiferOdds = 0.02;

        private readonly double _latitude, _longitude;

        // A dry zone alone cannot pick the game's desert textures or plants. In the
        // sweep, central Cairo was 86% built up. Pavement hides open ground, and
        // neither pavement nor a shrub canopy establishes how green a place is.
        internal TreeClimate WithGround(LandShares? land, double? ratio, double lat, double lon, out string rule, string? mappedSource = null)
        {
            bool dryZone = Code >= 4 && Code <= 7;
            if (!dryZone)
            {
                rule = Group == ClimateGroup.ColdSteppe ? "dry highland woodland, no desert climate"
                    : ColdWinterInterior ? "inland Mediterranean climate with a cold winter, temperate terrain"
                    : DrySummerContinental ? "continental dry summer, dry grass"
                    : "outside desert and steppe climates";
                return this;
            }

            if (land is LandShares s && ratio is double rain && rain >= 0 && rain < 1)
            {
                // The wetter the climate, the stronger the evidence required. The
                // 40% floor separates exposed desert cities from grass and cropland.
                double exposed = s.Bare / Math.Max(0.0001, s.Bare + s.Trees + s.Grass + s.Crops);
                // The same rain penalty applies to both classes. Steppe also needs
                // bare soil to outnumber greener cover, even in a very dry year.
                bool steppe = Code == 6 || Code == 7;
                double required = Math.Max(steppe ? 0.50 : 0.40, 0.40 + Math.Max(0, rain - 0.5));
                double open = Math.Max(0.0001, 1 - s.Built);
                // In dense desert cities count bare ground against the land still
                // visible. Keep a minimum sample so a tiny vacant lot cannot decide.
                bool veryDry = !steppe && rain < 0.5;
                double floor = veryDry ? Math.Max(0.02, Math.Min(0.08, 0.40 * open)) : 0.08;
                // WorldCover labels open desert scrub as shrubs or grass. Require
                // substantial scrub, extreme dryness and little woodland or farming.
                bool scrub = veryDry && s.Shrub >= 0.40 && s.Shrub + s.Grass + s.Bare >= 0.80
                    && s.Trees + s.Crops <= 0.05;
                bool desert = scrub || (s.Bare >= floor && exposed >= required);
                rule = scrub
                    ? "desert climate below half the dry limit, at least 40% shrubs and 80% open scrub, grass or bare land, at most 5% trees and crops"
                    : FormattableString.Invariant($"bare land {s.Bare:P1} ({s.Bare/open:P1} outside built-up land, need {floor:P1} of all land), bare share against grass, trees and crops {exposed:P1} (need {required:P1}): {(desert ? "desert" : "too little exposed soil for desert")}");
                if (desert)
                    return new TreeClimate(Code, Region, mappedSource ?? Source, lat, lon, desert: true);
            }
            else if (land.HasValue && ratio >= 1)
                rule = "rain reaches the dry limit, no desert";
            else
            {
                rule = "insufficient rain or land evidence, temperate ground";
                if (Code == 5 || Code == 7) return new TreeClimate(Code, Region, Source, lat, lon);
            }

            if (Group != ClimateGroup.Arid) return this;
            // Warm dry country without desert evidence gets open broadleaf
            // woodland. Keep the mapped code for the report and the climate Layer.
            return new TreeClimate(Code, Region, Source, lat, lon, ClimateGroup.Arid,
                MediterraneanAridShare, mildDryCoast: NearMediterraneanCoast(lat, lon), warmDry: true);
        }

        public bool Desert { get; }
        internal bool AllowsPalms(double latitude) => MildDryCoast || (Desert && Code == 4)
            || Math.Abs(latitude) <= Import.TreesPlan.WarmLatitudeDegrees;
        // Dsa has hot, dry summers even where winter precipitation lifts annual rainfall.
        private bool DrySummerContinental => Code == 17 && Group == ClimateGroup.TemperateContinental;
        internal bool ColdWinterInterior => Code >= 8 && Code <= 10 && _blend.Any(b => b.Group == ClimateGroup.ColdSteppe)
            && !NearMediterraneanCoast(_latitude, _longitude);
        internal bool DryGround => Group == ClimateGroup.Arid || Group == ClimateGroup.ColdSteppe || Group == ClimateGroup.Mediterranean || DrySummerContinental;

        // Conservative core ranges, not a species distribution atlas. The game's
        // generic desert genera stand in only in southwestern North America.
        private bool AllowsDesertPlant(TreeSpeciesInfo species)
        {
            if (!Desert) return false;
            if (species.Name.IndexOf("Saguaro", StringComparison.OrdinalIgnoreCase) >= 0)
                return (_latitude >= 32 && _latitude <= 33.9 && _longitude >= -113.8 && _longitude <= -110.8)
                    || (_latitude >= 28.5 && _latitude < 32 && _longitude >= -111.6 && _longitude <= -110.6);
            if (species.Name.IndexOf("Joshua", StringComparison.OrdinalIgnoreCase) >= 0)
                return _latitude >= 34 && _latitude <= 36.5 && _longitude >= -117.8 && _longitude <= -115;
            return _latitude >= 26 && _latitude <= 37 && _longitude >= -117.8 && _longitude <= -104;
        }

        /// <summary>Australia, where eucalyptus is the tree.</summary>
        private bool Australia => _latitude >= -45d && _latitude <= -9d && _longitude >= 110d && _longitude <= 156d;

        private TreeClimate(int code, TreeRegion region, string source, double latitudeDegrees = double.NaN, double longitudeDegrees = double.NaN,
            ClimateGroup dryGroup = ClimateGroup.ColdSteppe, double dryShare = 0d, bool mildDryCoast = false, bool desert = false, bool warmDry = false)
        {
            Code = Math.Max(0, code);
            Region = region;
            Source = source;
            _latitude = latitudeDegrees; _longitude = longitudeDegrees;
            Desert = desert;
            MildDryCoast = mildDryCoast;
            _blend = mildDryCoast || warmDry ? new[] { (ClimateGroup.Mediterranean, 1d) } : BlendOf(code);
            if (Tuned && _blend.Length == 1 && _blend[0].Group == ClimateGroup.Polar && Math.Abs(latitudeDegrees) < AlpineTundraLatitude)
                _blend = new[] { (ClimateGroup.BorealAlpine, 1d) };
            if (dryShare > 0d)
            {
                // A zone that is nearly as dry as steppe (or a steppe with mild winters): that share of it is the dry group.
                var mixed = _blend.Where(b => b.Group != dryGroup).Select(b => (b.Group, b.Share * (1d - dryShare))).Where(b => b.Item2 > 0.001).ToList();
                mixed.Add((dryGroup, 1d - mixed.Sum(b => b.Item2)));
                _blend = mixed.OrderByDescending(b => b.Item2).ToArray();
            }
            Group = _blend[0].Group;
            ConiferOdds = Tuned ? _blend.Sum(b => b.Share * (b.Group == ClimateGroup.Tropical ? TunedTropicalConiferOdds : ConiferOddsByGroup[(int)b.Group])) : Mix(ConiferOddsByGroup);
            // The dry interior needs pine stands, not just heavier pine within the conifer pool.
            if (Group == ClimateGroup.ColdSteppe && Region == TreeRegion.NorthAmerica)
                ConiferOdds *= 1 + 2 * _blend[0].Share;
            if (desert && Region != TreeRegion.NorthAmerica) ConiferOdds *= 0.3;
            BushShare = Mix(BushShareByGroup);
            TreeCoverKeep = Mix(TreeCoverKeepByGroup);
        }

        /// <summary>The Köppen-Geiger code (1 to 30) the climate stands for; 0 when only latitude was known.</summary>
        public int Code { get; }

        /// <summary>The main climate group.</summary>
        public ClimateGroup Group { get; }

        /// <summary>Mild dry coastal blend near a Mediterranean climate.</summary>
        public bool MildDryCoast { get; }

        internal bool HasAridBlend => _blend.Any(part => part.Group == ClimateGroup.Arid);

        public TreeRegion Region { get; }

        /// <summary>Where the zone came from, for the report.</summary>
        public string Source { get; }

        /// <summary>Odds multiplier on the conifer lean.</summary>
        public double ConiferOdds { get; }

        /// <summary>Share of tree-cover and park trees that are bushes.</summary>
        public double BushShare { get; }

        /// <summary>Share of tree-cover spots that keep their tree.</summary>
        public double TreeCoverKeep { get; }

        /// <summary>The weight of a species in this climate, before normalising within its class. Zero excludes a plant from every pool.</summary>
        public double Weight(TreeSpeciesInfo species)
        {
            if (species == null) throw new ArgumentNullException(nameof(species));
            if ((species.Genus == TreeGenus.Cactus || species.Genus == TreeGenus.Succulent) && !AllowsDesertPlant(species)) return 0d;
            double w = 0;
            if (Genera.TryGetValue(species.Genus, out double[]? row))
                foreach ((ClimateGroup group, double share) in _blend) w += share * row[(int)group];
            else w = 1d;
            if (species.Region != TreeRegion.Other && Region != TreeRegion.Other)
                w *= species.Region == Region ? OwnRegionFactor : OtherRegionFactor;
            // Use the Sylvester palm as a date palm stand-in in dry towns.
            if (species.Genus == TreeGenus.Palm)
            {
                if (DryGround && species.Name.IndexOf("Coconut", StringComparison.OrdinalIgnoreCase) >= 0) return 0;
                if (MildDryCoast) w *= 0.5;
                if (Desert && Australia) w *= 0.08;
                else if (Desert && Region != TreeRegion.NorthAmerica)
                    w = species.Name.IndexOf("Sylvester", StringComparison.OrdinalIgnoreCase) >= 0 ? 2 : 0.6;
                else if (Desert) w *= 0.25;
            }
            if (Desert && Region != TreeRegion.NorthAmerica && !Australia)
            {
                if (species.Genus == TreeGenus.Oak || species.Genus == TreeGenus.Poplar) w *= 0.15;
                if (species.Genus == TreeGenus.Fig || species.Genus == TreeGenus.Eucalyptus) w = 1.2;
            }
            // A warm East Asian forest gets the catalogue's bamboo, fig and broadleaf
            // trees in preference to northern birch and imported temperate species.
            if ((Code == 11 || Code == 14) && _longitude >= 100 && _longitude <= 145 && _latitude >= 20 && _latitude <= 36)
            {
                if (species.Region != TreeRegion.Other || species.Genus == TreeGenus.Birch) w *= 0.25;
                if (species.Genus == TreeGenus.Fig || species.Genus == TreeGenus.Bamboo) w = 1;
            }
            if (DrySummerContinental && species.Genus == TreeGenus.Spruce) w *= 0.35;
            if (Australia)
            {
                if (species.Genus == TreeGenus.Eucalyptus) w = Math.Max(w, 1d) * 6d;
                else if (species.Genus != TreeGenus.Palm && species.Genus != TreeGenus.Fig && species.Genus != TreeGenus.CabbageTree
                    && species.Genus != TreeGenus.Bush && species.Genus != TreeGenus.FlowerBush) w *= 0.15;
            }
            return Math.Max(w, 0.01);
        }

        /// <summary>"Köppen Dfb (cold, no dry season, warm summer): temperate continental, Europe".</summary>
        public string Describe()
        {
            string zone = Code > 0 ? "Köppen " + KoppenGeiger.Symbol(Code) + " (" + KoppenGeiger.Description(Code) + ")" : "no climate zone on land nearby";
            string groups = string.Join(" with ", _blend.Select(b => GroupNames[(int)b.Group] + (_blend.Length > 1 ? " " + (b.Share * 100).ToString("0", CultureInfo.InvariantCulture) + "%" : "")));
            string region = Region == TreeRegion.Europe ? "Europe" : Region == TreeRegion.NorthAmerica ? "North America" : "outside Europe and North America";
            return zone + ": " + groups + ", " + region + " (" + Source + ")";
        }

        /// <summary>
        /// The climate of a map: the commonest Köppen-Geiger zone on land over a 9 x 9 grid of
        /// points across the playable area (ties go to the zone nearest the centre); over open sea
        /// the nearest land within one degree; with no land at all, a zone from latitude alone.
        /// </summary>
        public static TreeClimate ForMap(MapCoordinateContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            Wgs84Coordinate centre = context.CenterWgs84;
            TreeRegion region = RegionOf(centre.LatitudeDegrees, centre.LongitudeDegrees);
            double width = context.GeometryProfile.Cs2WidthMeters;
            var counts = new int[KoppenGeiger.MaxCode + 1];
            var nearest = new double[KoppenGeiger.MaxCode + 1];
            const int n = 9;
            for (int r = 0; r < n; r++)
                for (int c = 0; c < n; c++)
                {
                    double x = ((c + 0.5) / n - 0.5) * width, z = ((r + 0.5) / n - 0.5) * width;
                    Wgs84Coordinate p = context.CS2ToReal(new Cs2HorizontalCoordinate(x, z));
                    int code = KoppenGeiger.CodeAt(p.LatitudeDegrees, p.LongitudeDegrees);
                    if (code == 0) continue;
                    double d = x * x + z * z;
                    if (counts[code]++ == 0 || d < nearest[code]) nearest[code] = d;
                }
            int best = 0;
            for (int code = 1; code <= KoppenGeiger.MaxCode; code++)
                if (counts[code] > counts[best] || (counts[code] == counts[best] && counts[code] > 0 && nearest[code] < nearest[best])) best = code;
            if (best > 0) return new TreeClimate(best, region, "Beck et al. 2023 Köppen-Geiger map, 1991-2020", centre.LatitudeDegrees, centre.LongitudeDegrees);

            int coast = NearestLand(centre.LatitudeDegrees, centre.LongitudeDegrees);
            if (coast > 0) return new TreeClimate(coast, region, "Beck et al. 2023 Köppen-Geiger map, nearest land to the map", centre.LatitudeDegrees, centre.LongitudeDegrees);
            return new TreeClimate(-(int)FromLatitude(centre.LatitudeDegrees) - 1, region, "latitude alone: no land within one degree", centre.LatitudeDegrees, centre.LongitudeDegrees);
        }

        /// <summary>Rain over Köppen's own dry-climate limit: at or under this a cold zone counts wholly as cold dry interior.</summary>
        public const double DryRatio = 1.3;

        /// <summary>From this ratio up the zone is taken as the climate map gives it.</summary>
        public const double MoistRatio = 1.6;

        /// <summary>
        /// The same climate, corrected by the place's own rain and warmth. The climate map files cool highlands of dry
        /// country under the cold classes: Tusayan, Arizona is Dsa and the Wasatch Plateau Dfb on it, both with about
        /// 330 mm of rain a year, and both got linden, hickory and spruce forest (the owner, 2026-12-05). Köppen's own
        /// limit for a dry climate is 20 times the mean yearly temperature, plus 280 mm when 70% of the rain falls in
        /// the warm half of the year, 0 when 70% falls in the cold half and 140 otherwise. A temperate continental or
        /// boreal zone whose rain is at most <see cref="DryRatio"/> times that limit becomes the cold dry interior,
        /// fading out at <see cref="MoistRatio"/>. A Mediterranean zone clearly under the limit takes a dry share too; a steppe with
        /// mild winters becomes Mediterranean with the dry interior. Mild coastal steppe gets
        /// the same Mediterranean and arid blend as Los Angeles. Oceanic, tropical and hot desert zones are left alone.
        /// </summary>
        public TreeClimate WithRain(IReadOnlyList<double> monthlyTemperatureCelsius, IReadOnlyList<double> monthlyPrecipitationMillimetres, double latitudeDegrees, double longitudeDegrees = double.NaN)
        {
            if (double.IsNaN(longitudeDegrees)) longitudeDegrees = _longitude;
            if (monthlyTemperatureCelsius == null || monthlyPrecipitationMillimetres == null || monthlyTemperatureCelsius.Count != 12 || monthlyPrecipitationMillimetres.Count != 12 || Code <= 0) return this;
            TreeClimate here = double.IsNaN(_longitude) && !double.IsNaN(longitudeDegrees) ? new TreeClimate(Code, Region, Source, latitudeDegrees, longitudeDegrees) : this; // the place, for where plant families grow
            double ratio = DryLimitRatio(monthlyTemperatureCelsius, monthlyPrecipitationMillimetres, latitudeDegrees), coldest = monthlyTemperatureCelsius.Min(), rain = monthlyPrecipitationMillimetres.Sum();
            bool mildWinter = coldest >= MildWinterCelsius;
            string measured = rain.ToString("0", CultureInfo.InvariantCulture) + " mm of rain a year is " + ratio.ToString("0.00", CultureInfo.InvariantCulture) + " times the limit of a dry climate";
            ClimateGroup main = _blend[0].Group;
            if ((Code == 6 || Code == 7) && mildWinter
                && NearMediterraneanCoast(latitudeDegrees, longitudeDegrees))
                return new TreeClimate(Code, Region, Source + "; " + measured + ", so mild coastal steppe near a Mediterranean zone",
                    latitudeDegrees, longitudeDegrees, ClimateGroup.Arid,
                    MediterraneanAridShare * Math.Max(0, Math.Min(1, (MediterraneanMoistRatio - ratio) / (MediterraneanMoistRatio - MediterraneanDryRatio))), mildDryCoast: true);
            if (Code == 5 || Code == 7)
            {
                // A steppe with mild winters is dry Mediterranean country (Madrid, Zaragoza, Santiago de Chile), not the cold interior.
                if (!mildWinter) return here;
                return new TreeClimate(Code, Region, Source + "; coldest month " + coldest.ToString("0", CultureInfo.InvariantCulture) + " °C, so a mild-winter steppe: Mediterranean with the dry interior",
                    latitudeDegrees, longitudeDegrees, ClimateGroup.Mediterranean, WarmSteppeMediterraneanShare);
            }
            if (double.IsInfinity(ratio)) return here;
            if (_blend.Any(b => b.Group == ClimateGroup.TemperateContinental || b.Group == ClimateGroup.BorealAlpine))
            {
                double share = Math.Max(0d, Math.Min(1d, (MoistRatio - ratio) / (MoistRatio - DryRatio)));
                if (share <= 0.001) return here;
                return new TreeClimate(Code, Region, Source + "; " + measured + ", so " + (share * 100).ToString("0", CultureInfo.InvariantCulture) + "% cold dry interior", latitudeDegrees, longitudeDegrees, ClimateGroup.ColdSteppe, share);
            }
            if (main == ClimateGroup.Mediterranean)
            {
                // Only a Mediterranean place clearly under the dry limit (the owner, 2026-12-05): Los Angeles and Ankara, not Davis, Monaco or Athens.
                double share = Math.Max(0d, Math.Min(1d, (MediterraneanMoistRatio - ratio) / (MediterraneanMoistRatio - MediterraneanDryRatio)));
                if (share <= 0.001) return here;
                ClimateGroup dry = mildWinter ? ClimateGroup.Arid : ClimateGroup.ColdSteppe;
                if (mildWinter) share *= MediterraneanAridShare * _blend[0].Share;
                return new TreeClimate(Code, Region, Source + "; " + measured + ", so " + (share * 100).ToString("0", CultureInfo.InvariantCulture) + "% " + GroupNames[(int)dry], latitudeDegrees, longitudeDegrees, dry, share,
                    mildDryCoast: mildWinter && Region == TreeRegion.NorthAmerica && NearMediterraneanCoast(latitudeDegrees, longitudeDegrees));
            }
            return here;
        }

        // Require both nearby open sea and a Mediterranean climate cell.
        private const double CoastalNeighbourhoodKm = 80d;

        private static bool NearMediterraneanCoast(double latitude, double longitude)
        {
            if (double.IsNaN(longitude) || Math.Abs(latitude) > 85d) return false;
            const double step = 0.1; // The resolution of the climate map.
            const double latitudeKm = 111.2 * step;
            double longitudeKm = latitudeKm * Math.Cos(latitude * Math.PI / 180d);
            int rows = (int)(CoastalNeighbourhoodKm / latitudeKm), columns = (int)(CoastalNeighbourhoodKm / longitudeKm);
            bool coast = false, mediterranean = false;
            for (int north = -rows; north <= rows; north++)
                for (int east = -columns; east <= columns; east++)
                {
                    double dy = north * latitudeKm, dx = east * longitudeKm;
                    if (dx * dx + dy * dy > CoastalNeighbourhoodKm * CoastalNeighbourhoodKm) continue;
                    int code = KoppenGeiger.CodeAt(latitude + north * step, longitude + east * step);
                    coast |= code == 0;
                    mediterranean |= code >= 8 && code <= 10;
                    if (coast && mediterranean) return true;
                }
            return false;
        }

        /// <summary>A coldest month at least this warm is a mild winter.</summary>
        public const double MildWinterCelsius = 2d; // Madrid's coldest month is 4 °C, Tusayan's 0, Ankara's and Denver's -2

        /// <summary>Share of Mediterranean in a mild-winter steppe.</summary>
        public const double WarmSteppeMediterraneanShare = 0.6;

        /// <summary>Rain over the dry limit at or under which a Mediterranean place takes its full dry share; none from <see cref="MediterraneanMoistRatio"/>.</summary>
        public const double MediterraneanDryRatio = 1.0;
        public const double MediterraneanMoistRatio = 1.3;

        /// <summary>The most of a mild-winter Mediterranean place that becomes arid.</summary>
        public const double MediterraneanAridShare = 0.5;

        /// <summary>
        /// Yearly rain over Köppen's limit for a dry climate: 20 times the mean yearly temperature, plus 280 mm when 70% of the
        /// rain falls in the warm half of the year, 0 when 70% falls in the cold half, 140 otherwise. Infinity where the limit is not above 0.
        /// </summary>
        public static double DryLimitRatio(IReadOnlyList<double> monthlyTemperatureCelsius, IReadOnlyList<double> monthlyPrecipitationMillimetres, double latitudeDegrees)
        {
            double warmth = monthlyTemperatureCelsius.Average(), rain = monthlyPrecipitationMillimetres.Sum(), warmHalf = 0;
            for (int m = 0; m < 12; m++)
                if ((m >= 3 && m <= 8) == (latitudeDegrees >= 0)) warmHalf += monthlyPrecipitationMillimetres[m];
            double limit = 20d * warmth + (rain > 0 && warmHalf >= 0.7 * rain ? 280d : rain > 0 && warmHalf <= 0.3 * rain ? 0d : 140d);
            return limit <= 0d || rain <= 0d ? double.PositiveInfinity : rain / limit;
        }

        /// <summary>A climate for a given Köppen-Geiger code and region (tests and fallbacks).</summary>
        public static TreeClimate For(int koppenCode, TreeRegion region)
        {
            if (koppenCode < 1 || koppenCode > KoppenGeiger.MaxCode) throw new ArgumentOutOfRangeException(nameof(koppenCode));
            return new TreeClimate(koppenCode, region, "zone forced by the request");
        }

        /// <summary>The region of a point, by the box table.</summary>
        public static TreeRegion RegionOf(double latitudeDegrees, double longitudeDegrees)
        {
            foreach (var box in RegionBoxes)
                if (latitudeDegrees >= box.South && latitudeDegrees <= box.North && longitudeDegrees >= box.West && longitudeDegrees <= box.East)
                    return box.Region;
            return TreeRegion.Other;
        }

        /// <summary>
        /// Groups per Köppen-Geiger code; two groups where a zone lies between them (Csb is
        /// Mediterranean with oceanic summers, Cfa humid subtropical between oceanic and continental).
        /// A negative code is a group from latitude alone (-1 - group).
        /// </summary>
        private static (ClimateGroup, double)[] BlendOf(int code)
        {
            if (code < 0) return new[] { ((ClimateGroup)(-code - 1), 1d) };
            switch (code)
            {
                case 1: case 2: case 3: return One(ClimateGroup.Tropical);
                case 4: case 6: return One(ClimateGroup.Arid);
                case 5: case 7: return One(ClimateGroup.ColdSteppe); // BWk, BSk: no saguaros on the Colorado Plateau
                case 8: return One(ClimateGroup.Mediterranean);
                case 9: case 10: return Two(ClimateGroup.Mediterranean, ClimateGroup.TemperateOceanic, 0.6);
                case 11: return Two(ClimateGroup.TemperateContinental, ClimateGroup.Tropical, 0.5);
                case 12: case 13: case 15: return One(ClimateGroup.TemperateOceanic);
                case 14: return Two(ClimateGroup.TemperateOceanic, ClimateGroup.TemperateContinental, 0.5);
                case 16: return Two(ClimateGroup.TemperateOceanic, ClimateGroup.BorealAlpine, 0.5);
                case 17: case 18: case 21: case 22: case 25: case 26: return One(ClimateGroup.TemperateContinental);
                case 19: case 20: case 23: case 24: case 27: case 28: return One(ClimateGroup.BorealAlpine);
                default: return One(ClimateGroup.Polar);
            }

            static (ClimateGroup, double)[] One(ClimateGroup g) => new[] { (g, 1d) };
            static (ClimateGroup, double)[] Two(ClimateGroup a, ClimateGroup b, double shareA) => new[] { (a, shareA), (b, 1d - shareA) };
        }

        /// <summary>The documented fallback with no land nearby: tropical within 23.5 degrees, then Mediterranean to 40, oceanic to 55, boreal to 66, polar beyond.</summary>
        private static ClimateGroup FromLatitude(double latitudeDegrees)
        {
            double lat = Math.Abs(latitudeDegrees);
            return lat <= 23.5 ? ClimateGroup.Tropical : lat <= 40 ? ClimateGroup.Mediterranean : lat <= 55 ? ClimateGroup.TemperateOceanic
                : lat <= 66 ? ClimateGroup.BorealAlpine : ClimateGroup.Polar;
        }

        /// <summary>The zone of the nearest land cell, ring by ring out to one degree; 0 when there is none.</summary>
        private static int NearestLand(double latitude, double longitude)
        {
            for (int ring = 1; ring <= 10; ring++)
            {
                double d = ring * 0.1;
                for (int k = -ring; k <= ring; k++)
                    foreach ((double dLat, double dLon) in new[] { (d, k * 0.1), (-d, k * 0.1), (k * 0.1, d), (k * 0.1, -d) })
                    {
                        int code = KoppenGeiger.CodeAt(latitude + dLat, longitude + dLon);
                        if (code > 0) return code;
                    }
            }
            return 0;
        }

        private double Mix(double[] byGroup) => _blend.Sum(b => b.Share * byGroup[(int)b.Group]);
    }
}
