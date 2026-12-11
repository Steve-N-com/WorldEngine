using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Trees
{
    /// <summary>
    /// How tree species spread over the map. A smooth, irregular noise field per species (value
    /// noise, three octaves, each turned to its own angle so no lattice runs along the map axes)
    /// decides which species leads at a point: the species whose field is highest. Near the line
    /// where two fields are level, trees mix between the two by how far each field leads, so stands
    /// fade into each other instead of meeting at an edge, and a minority of other species of the
    /// same class grows everywhere. Classes come first: orchards grow fruit trees, parks broadleaf
    /// trees, tree cover conifers or broadleaf trees by <see cref="ForestClimate"/>; bushes are only
    /// ever scattered singly. Within a class each species weighs as the place's climate zone and
    /// region say (<see cref="TreeClimate"/>), and leads on a share of the ground in proportion.
    /// Everything follows from the request's seed and the tree's own seed.
    /// </summary>
    public static class SpeciesMix
    {
        /// <summary>Share of trees that take a random species of their class (by weight) instead of the leading one.</summary>
        public const double MinorityShare = 0.15;

        /// <summary>Share of forest trees of the other class (broadleaf in a conifer stand and the reverse).</summary>
        public const double OtherClassShare = 0.08;

        /// <summary>
        /// How far one species' key must lead before it is nearly alone; sets the width of the mixed
        /// band. Keys are ln(u) / weight with u the species' field made even (0 to 1); 0.08 in key
        /// units is about 0.03 in field units near the top of the field.
        /// </summary>
        private const double Softness = 0.08;

        /// <summary>Width of the band, in conifer-lean units, over which forest turns from broadleaf to conifer.</summary>
        private const double ClassSoftness = 0.12;

        private static readonly double[] Wavelengths = { 700d, 300d, 130d };
        private static readonly double[] Weights = { 0.6, 0.3, 0.1 };
        private static readonly double[] Angles = { 0.37, 1.21, 2.03 };
        private static readonly double FieldSpread = MeasureSpread();

        [ThreadStatic] private static double[]? _fields;

        /// <summary>The class each tree of a scatter gets. Runs in parallel; the result depends only on the inputs.</summary>
        public static TreeClass[] Classes(TreesPlan trees, uint noiseSeed, ForestClimate climate, CancellationToken token, MappedTrees? mapped = null)
        {
            var classes = new TreeClass[trees.Count];
            Parallel.For(0, trees.Count, new ParallelOptions { CancellationToken = token }, i =>
                classes[i] = ClassOf(trees.Origin(i), trees.X(i), trees.Z(i), trees.Seed(i), noiseSeed, climate, trees.LeafAt(i, mapped)));
            return classes;
        }

        /// <summary>Share of trees of the mapped leaf type in a wood the map gives one (the rest are of the other).</summary>
        public const double MappedLeafShare = 0.92;

        /// <summary>The class of one tree.</summary>
        public static TreeClass ClassOf(TreeOrigin origin, double x, double z, uint seed, uint noiseSeed, ForestClimate climate, MappedLeaf mapped = MappedLeaf.Unknown)
        {
            if (origin == TreeOrigin.Orchard) return TreeClass.Fruit;
            if (origin != TreeOrigin.Mapped && Unit(TreeScatter.Mix(seed ^ 0x3C6EF372u)) < climate.BushShare) return TreeClass.Bush;
            // Where OpenStreetMap gives the wood or the trees a leaf type, that decides, park or not.
            if (mapped != MappedLeaf.Unknown)
            {
                double share = mapped == MappedLeaf.Conifer ? MappedLeafShare : mapped == MappedLeaf.Broadleaf ? 1d - MappedLeafShare : 0.5;
                return Unit(TreeScatter.Mix(seed ^ 0x510E527Fu)) < share ? TreeClass.Conifer : TreeClass.Broadleaf;
            }
            if (origin == TreeOrigin.Park) return TreeClass.Broadleaf;
            // Conifer stands where the conifer field (made even, 0 to 1) lies below the place's lean
            // towards conifers, with a soft band and some trees of the other class everywhere.
            double field = Even(Field(TreeScatter.Mix(noiseSeed ^ 0xA54FF53Au), x, z));
            double lean = climate.ConiferLean(x, z);
            double conifer = Math.Max(0d, Math.Min(1d, (lean - field) / ClassSoftness + 0.5));
            conifer = OtherClassShare + (1d - 2d * OtherClassShare) * conifer;
            return Unit(TreeScatter.Mix(seed ^ 0x510E527Fu)) < conifer ? TreeClass.Conifer : TreeClass.Broadleaf;
        }

        /// <summary>
        /// One of <paramref name="candidates"/> (indices into the Mod's species list) for a tree at
        /// (x, z): mostly the species that leads there, mixed near the boundaries, with a minority
        /// picked at random. <paramref name="weights"/> (one per candidate, above 0, mean about 1)
        /// set how much ground each species leads on: each field is made even and turned into the key
        /// ln(u) / weight, whose largest value wins (weighted sampling by Efraimidis and Spirakis), so a
        /// species leads on a share of the ground in proportion to its weight; equal weights give the
        /// same leaders as the fields themselves. The minority is drawn by weight too.
        /// </summary>
        public static int Pick(IReadOnlyList<int> candidates, IReadOnlyList<double> weights, double x, double z, uint seed, uint noiseSeed, bool scattered)
        {
            int n = candidates.Count;
            if (n == 1) return candidates[0];
            if (scattered || Unit(TreeScatter.Mix(seed ^ 0x9B05688Cu)) < MinorityShare)
            {
                double sum = 0;
                for (int k = 0; k < n; k++) sum += weights[k];
                double r = Unit(TreeScatter.Mix(seed ^ 0x1F83D9ABu)) * sum;
                for (int k = 0; k < n; k++)
                {
                    r -= weights[k];
                    if (r < 0) return candidates[k];
                }
                return candidates[n - 1];
            }
            double[] fields = _fields != null && _fields.Length >= n ? _fields : (_fields = new double[Math.Max(n, 32)]);
            double best = double.MinValue;
            for (int k = 0; k < n; k++)
            {
                double even = Math.Max(1e-12, Even(Field(TreeScatter.Mix(noiseSeed + (uint)candidates[k] * 0x9E3779B9u), x, z)));
                fields[k] = Math.Log(even) / weights[k];
                if (fields[k] > best) best = fields[k];
            }
            double total = 0;
            for (int k = 0; k < n; k++) total += fields[k] = Math.Exp((fields[k] - best) / Softness);
            double u = Unit(TreeScatter.Mix(seed ^ 0x5BE0CD19u)) * total;
            for (int k = 0; k < n; k++)
            {
                u -= fields[k];
                if (u < 0) return candidates[k];
            }
            return candidates[n - 1];
        }

        /// <summary>A smooth noise field, about 0 to 1 with mean 0.5, features of several hundred metres; turned so no lattice follows the map axes.</summary>
        public static double Field(uint seed, double x, double z)
        {
            double sum = 0;
            for (int o = 0; o < Wavelengths.Length; o++)
            {
                uint s = TreeScatter.Mix(seed + (uint)o * 0x632BE5ABu);
                double c = Math.Cos(Angles[o]), sn = Math.Sin(Angles[o]);
                double u = (x * c - z * sn) / Wavelengths[o] + Unit(s) * 1024d;
                double v = (x * sn + z * c) / Wavelengths[o] + Unit(TreeScatter.Mix(s)) * 1024d;
                sum += Weights[o] * Value(s, u, v);
            }
            return sum;
        }

        /// <summary>Maps a field value to an even spread over 0 to 1 (normal approximation of the field's distribution).</summary>
        private static double Even(double field) => Phi((field - 0.5) / FieldSpread);

        private static double Value(uint seed, double u, double v)
        {
            double fu = Math.Floor(u), fv = Math.Floor(v);
            int i = (int)fu, j = (int)fv;
            double a = Fade(u - fu), b = Fade(v - fv);
            double h00 = Lattice(seed, i, j), h10 = Lattice(seed, i + 1, j), h01 = Lattice(seed, i, j + 1), h11 = Lattice(seed, i + 1, j + 1);
            double top = h00 + (h10 - h00) * a, bottom = h01 + (h11 - h01) * a;
            return top + (bottom - top) * b;
        }

        private static double Lattice(uint seed, int i, int j) =>
            Unit(TreeScatter.Mix(seed ^ TreeScatter.Mix((uint)i * 0x8DA6B343u ^ (uint)j * 0xD8163841u)));

        private static double Fade(double t) => t * t * t * (t * (t * 6 - 15) + 10);

        private static double Unit(uint h) => h / 4294967296d;

        /// <summary>Standard deviation of <see cref="Field"/>, measured once on fixed sample points.</summary>
        private static double MeasureSpread()
        {
            double sum = 0, squares = 0;
            const int n = 40000;
            for (int k = 0; k < n; k++)
            {
                double f = Field(TreeScatter.Mix((uint)k / 100u), (k % 200) * 97.3, (k / 200 % 200) * 89.1 - 5000);
                sum += f; squares += f * f;
            }
            double mean = sum / n;
            return Math.Sqrt(squares / n - mean * mean);
        }

        /// <summary>Standard normal distribution function (Abramowitz and Stegun 26.2.17, error below 1e-7).</summary>
        private static double Phi(double x)
        {
            double t = 1d / (1d + 0.2316419 * Math.Abs(x));
            double d = 0.3989422804014327 * Math.Exp(-x * x / 2d);
            double p = d * t * (0.319381530 + t * (-0.356563782 + t * (1.781477937 + t * (-1.821255978 + t * 1.330274429))));
            return x >= 0 ? 1d - p : p;
        }
    }

    /// <summary>
    /// Where conifers suit the place, as a lean from 0 (all broadleaf) to 1 (all conifer):
    /// latitude sets the base (0.1 up to 40 degrees, rising to 0.8 at 65 degrees and beyond);
    /// height above the valley floor adds up to 0.7 over the first 800 m; steep ground adds up to
    /// 0.1 at a slope of 0.7 (35 degrees). The valley floor is the 5th percentile of the map's
    /// terrain heights. The climate zone then multiplies the odds of a conifer
    /// (<see cref="TreeClimate.ConiferOdds"/>: more in boreal places, fewer in the tropics). The
    /// lean is kept within 0.05 to 0.95, so both classes grow everywhere. Without terrain only
    /// latitude and the zone count.
    /// </summary>
    public sealed class ForestClimate
    {
        private const double HeightForFullLean = 800d;
        private readonly TerrainPlan? _terrain;
        private readonly double _base;
        private readonly double _floor;
        private readonly double _coniferOdds;

        /// <param name="zone">The place's climate zone; null keeps the lean from latitude, height and slope alone and the temperate bush share.</param>
        public ForestClimate(double latitudeDegrees, TerrainPlan? terrain, double mapSizeMetres, TreeClimate? zone = null)
        {
            double lat = Math.Abs(latitudeDegrees);
            _base = 0.1 + 0.7 * Clamp01((lat - 40d) / 25d);
            _coniferOdds = zone?.ConiferOdds ?? 1d;
            BushShare = zone?.BushShare ?? 0.025;
            _terrain = terrain;
            if (terrain != null)
            {
                const int n = 64;
                var heights = new double[n * n];
                for (int r = 0; r < n; r++)
                    for (int c = 0; c < n; c++)
                        heights[r * n + c] = terrain.HeightAt((c + 0.5) / n * mapSizeMetres - mapSizeMetres / 2d, (r + 0.5) / n * mapSizeMetres - mapSizeMetres / 2d);
                Array.Sort(heights);
                _floor = heights[heights.Length / 20];
            }
        }

        public double ConiferLean(double x, double z)
        {
            double lean = _base;
            if (_terrain != null)
            {
                const double d = 15d;
                double gx = (_terrain.HeightAt(x + d, z) - _terrain.HeightAt(x - d, z)) / (2 * d);
                double gz = (_terrain.HeightAt(x, z + d) - _terrain.HeightAt(x, z - d)) / (2 * d);
                lean += 0.7 * Clamp01((_terrain.HeightAt(x, z) - _floor) / HeightForFullLean);
                lean += 0.1 * Clamp01(Math.Sqrt(gx * gx + gz * gz) / 0.7);
            }
            lean = Math.Max(0.05, Math.Min(0.95, lean));
            if (_coniferOdds != 1d) lean = lean * _coniferOdds / (lean * _coniferOdds + 1d - lean);
            return Math.Max(0.05, Math.Min(0.95, lean));
        }

        /// <summary>Share of tree-cover and park trees that are bushes, scattered one by one.</summary>
        public double BushShare { get; }

        private static double Clamp01(double v) => v < 0 ? 0 : v > 1 ? 1 : v;
    }
}
