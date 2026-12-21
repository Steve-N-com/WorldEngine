using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Import
{
    /// <summary>Why a tree is there.</summary>
    public enum TreeOrigin : byte
    {
        /// <summary>ESA WorldCover tree cover.</summary>
        TreeCover,

        /// <summary>An OpenStreetMap park.</summary>
        Park,

        /// <summary>An OpenStreetMap orchard.</summary>
        Orchard,

        /// <summary>An OpenStreetMap tree or tree row.</summary>
        Mapped,

        /// <summary>Garden and street trees on dry built-up land.</summary>
        Town
    }

    /// <summary>
    /// The kind of plant a species is. The Mod classifies the game's tree prefabs; Core decides
    /// which class each tree is and works only with classes and list indices, never prefab names.
    /// </summary>
    public enum TreeClass : byte
    {
        /// <summary>Deciduous trees: oak, birch, linden and the like. The default class.</summary>
        Broadleaf,

        /// <summary>Needle trees: spruce, pine, fir.</summary>
        Conifer,

        /// <summary>Fruit trees, for orchards.</summary>
        Fruit,

        /// <summary>Bushes and shrubs: only ever scattered singly, never a stand.</summary>
        Bush,

        /// <summary>Palms: in the list only where the place is warm, where they join the broadleaf stands.</summary>
        Palm
    }

    /// <summary>
    /// The Trees Layer as plain data: one entry per tree, in CS2 metres from the map centre (x east,
    /// z north), with its look decided here so the Mod makes no choices. Each tree has a
    /// <see cref="TreeClass"/>; its species is an index into a list the Mod fills from the game's
    /// tree prefabs, picked by <see cref="SpeciesMix"/> so species grow in irregular stands that
    /// fade into each other. Heights come from the applied terrain in the game.
    /// </summary>
    public sealed class TreesPlan
    {
        private readonly float[] _x, _z;
        private readonly uint[] _seeds;
        private readonly TreeOrigin[] _origins;
        private readonly TreeClass[] _classes;
        private readonly uint _noiseSeed;
        private IReadOnlyList<MappedTreeSpot>? _mappedSpots;
        private volatile Pools? _pools, _townPools;

        public TreesPlan(float[] x, float[] z, uint[] seeds, TreeOrigin[] origins, bool warmClimate)
            : this(x, z, seeds, origins, warmClimate, origins?.Select(o => o == TreeOrigin.Orchard ? TreeClass.Fruit : TreeClass.Broadleaf).ToArray()!, 0u, null)
        {
        }

        private TreesPlan(float[] x, float[] z, uint[] seeds, TreeOrigin[] origins, bool warmClimate, TreeClass[] classes, uint noiseSeed, TreeClimate? climate)
        {
            Climate = climate;
            _x = x ?? throw new ArgumentNullException(nameof(x));
            _z = z ?? throw new ArgumentNullException(nameof(z));
            _seeds = seeds ?? throw new ArgumentNullException(nameof(seeds));
            _origins = origins ?? throw new ArgumentNullException(nameof(origins));
            _classes = classes ?? throw new ArgumentNullException(nameof(classes));
            if (z.Length != x.Length || seeds.Length != x.Length || origins.Length != x.Length || classes.Length != x.Length)
                throw new ArgumentException("Every tree needs a position, a seed, an origin and a class.");
            WarmClimate = warmClimate;
            _noiseSeed = noiseSeed;
        }

        /// <summary>The same trees with their classes decided, the request's seed for the species fields and the place's climate.</summary>
        internal TreesPlan WithClasses(TreeClass[] classes, uint noiseSeed, TreeClimate? climate, MappedTrees? mapped = null)
        {
            var plan = new TreesPlan(_x, _z, _seeds, _origins, WarmClimate, classes, noiseSeed, climate) { _mappedSpots = _mappedSpots };
            // The genus OpenStreetMap names at each tree's place (an orchard's tree, a mapped street or park tree), TreeGenus + 1.
            if (_mappedSpots == null && (mapped == null || mapped.IsEmpty)) return plan;
            var genus = new byte[_x.Length];
            for (int i = 0; i < genus.Length; i++)
            {
                TreeGenus? fromMap = _mappedSpots != null && i < _mappedSpots.Count ? _mappedSpots[i].Genus : mapped?.GenusAt(_x[i], _z[i]);
                if (classes[i] != TreeClass.Bush && fromMap is TreeGenus g) genus[i] = (byte)((int)g + 1);
            }
            plan._mappedGenus = genus;
            return plan;
        }

        internal TreesPlan WithMappedSpots(IReadOnlyList<MappedTreeSpot> spots)
        {
            if (spots.Count == 0) return this;
            int count = spots.Count + Count;
            var x = new float[count];
            var z = new float[count];
            var seeds = new uint[count];
            var origins = new TreeOrigin[count];
            for (int i = 0; i < spots.Count; i++)
            {
                MappedTreeSpot spot = spots[i];
                x[i] = spot.X;
                z[i] = spot.Z;
                seeds[i] = spot.Seed;
                origins[i] = TreeOrigin.Mapped;
            }
            _x.CopyTo(x, spots.Count);
            _z.CopyTo(z, spots.Count);
            _seeds.CopyTo(seeds, spots.Count);
            _origins.CopyTo(origins, spots.Count);
            return new TreesPlan(x, z, seeds, origins, WarmClimate) { _mappedSpots = spots };
        }

        internal MappedLeaf LeafAt(int tree, MappedTrees? mapped) =>
            _mappedSpots != null && tree < _mappedSpots.Count ? _mappedSpots[tree].Leaf : mapped?.LeafAt(_x[tree], _z[tree]) ?? MappedLeaf.Unknown;

        /// <summary>The OpenStreetMap node or way that supplied a mapped tree.</summary>
        public string? MappedSourceId(int tree) => _mappedSpots != null && tree < _mappedSpots.Count ? _mappedSpots[tree].SourceId : null;

        private byte[]? _mappedGenus;

        /// <summary>The genus OpenStreetMap names where the tree stands, or null: the species is then chosen by class and climate.</summary>
        public TreeGenus? MappedGenus(int tree) => _mappedGenus == null || _mappedGenus[tree] == 0 ? (TreeGenus?)null : (TreeGenus)(_mappedGenus[tree] - 1);

        /// <summary>The place's climate zone and region, which weigh the species; null weighs them all alike.</summary>
        public TreeClimate? Climate { get; }

        public int Count => _x.Length;

        /// <summary>CS2 metres east of the map centre.</summary>
        public float X(int tree) => _x[tree];

        /// <summary>CS2 metres north of the map centre.</summary>
        public float Z(int tree) => _z[tree];

        public TreeOrigin Origin(int tree) => _origins[tree];

        /// <summary>The class of plant this tree is.</summary>
        public TreeClass Class(int tree) => _classes[tree];

        internal uint Seed(int tree) => _seeds[tree];

        /// <summary>
        /// True where palms suit the place: near the equator, in hot deserts and on mild dry coasts.
        /// </summary>
        public bool WarmClimate { get; }

        /// <summary>Within this latitude a place is warm enough for palms (<see cref="WarmClimate"/>).</summary>
        public const double WarmLatitudeDegrees = 30d;

        /// <summary>
        /// The tree's species as an index into the Mod's species list. The tree takes a species of
        /// its own class, or of the nearest class the list has (fruit and conifer fall back to
        /// broadleaf, broadleaf to conifer; a bush is never chosen for a tree while the list has any
        /// tree); within the class each species weighs as <see cref="Climate"/> says
        /// (<see cref="TreeClimate.Weight"/>). Pass the same list instance for every tree.
        /// </summary>
        public int Species(int tree, IReadOnlyList<TreeSpeciesInfo> species)
        {
            if (species == null) throw new ArgumentNullException(nameof(species));
            if (species.Count < 1) throw new ArgumentOutOfRangeException(nameof(species));
            Pools? pools = _pools;
            if (pools == null || !ReferenceEquals(pools.List, species))
                _pools = pools = new Pools(species, species.Select(s => s.Class).ToArray(),
                    species.Select(s => Climate?.Weight(s) ?? 1d).ToArray(), WarmClimate, species.Select(s => s.Genus).ToArray());
            // A tree whose genus the map names takes a species of that genus when the game has one (not a bush).
            // (An orchard of any other fruit or nut is TreeGenus.Other: the game's fruit trees without a genus of their own, its apple tree.)
            if (MappedGenus(tree) is TreeGenus genus && pools.OfGenus(genus) is int[] of
                && (genus == TreeGenus.Other ? of.Where(i => species[i].Class == TreeClass.Fruit).ToArray() : of) is int[] named && named.Length > 0)
                return named[(int)(TreeScatter.Mix(_seeds[tree] ^ 0x1F83D9ABu) % (uint)named.Length)];
            if (_origins[tree] == TreeOrigin.Town)
            {
                Pools? townPools = _townPools;
                if (townPools == null || !ReferenceEquals(townPools.List, species))
                    _townPools = townPools = new Pools(species, species.Select(s => s.Class).ToArray(),
                        species.Select(s => (Climate?.Weight(s) ?? 1d) * TownAccent(s.Genus)).ToArray(), WarmClimate);
                return Pick(tree, townPools);
            }
            return Pick(tree, pools);
        }

        private static double TownAccent(TreeGenus genus) =>
            genus == TreeGenus.Cactus || genus == TreeGenus.Succulent ? 0.04d : 1d;

        /// <summary>
        /// As <see cref="Species(int, IReadOnlyList{TreeSpeciesInfo})"/> for a list known only by
        /// class: every species of a class weighs the same.
        /// </summary>
        public int Species(int tree, IReadOnlyList<TreeClass> species)
        {
            if (species == null) throw new ArgumentNullException(nameof(species));
            if (species.Count < 1) throw new ArgumentOutOfRangeException(nameof(species));
            Pools? pools = _pools;
            if (pools == null || !ReferenceEquals(pools.List, species))
                _pools = pools = new Pools(species, species.ToArray(), species.Select(_ => 1d).ToArray(), WarmClimate);
            return Pick(tree, pools);
        }

        private int Pick(int tree, Pools pools)
        {
            TreeClass kind = _classes[tree];
            (int[] candidates, double[] weights) = pools.For(kind);
            return SpeciesMix.Pick(candidates, weights, _x[tree], _z[tree], _seeds[tree], _noiseSeed, kind == TreeClass.Bush);
        }

        /// <summary>Rotation about the vertical axis, in radians.</summary>
        public float RotationRadians(int tree) => ((_seeds[tree] >> 4) & 1023) / 1023f * 6.2831853f;

        /// <summary>
        /// Growth for the game's tree state (ObjectUtils.InitializeTreeState: under 0.25 teen,
        /// under 0.6 adult, under 0.95 elderly): 15% young, 70% adult, 15% old, never a seedling or dead.
        /// </summary>
        public float Age(int tree)
        {
            uint h = TreeScatter.Mix(_seeds[tree] ^ 0x6A09E667u);
            float stage = (h & 0xFFFF) / 65536f, within = (h >> 16) / 65536f;
            if (stage < 0.15f) return 0.12f + within * 0.12f;
            if (stage < 0.85f) return 0.26f + within * 0.33f;
            return 0.61f + within * 0.24f;
        }

        /// <summary>A per-tree random seed for the game's own variation.</summary>
        public ushort VariationSeed(int tree) => (ushort)(_seeds[tree] >> 16);

        /// <summary>Counts per origin, for the report.</summary>
        internal Dictionary<TreeOrigin, int> CountByOrigin()
        {
            var counts = new Dictionary<TreeOrigin, int>();
            foreach (TreeOrigin origin in _origins) counts[origin] = (counts.TryGetValue(origin, out int n) ? n : 0) + 1;
            return counts;
        }

        /// <summary>The list indices a tree of each class chooses from, with fallbacks for classes the list lacks, and their weights.</summary>
        private sealed class Pools
        {
            private readonly int[][] _byClass;
            private readonly double[][] _weights;

            /// <param name="key">The caller's list instance, to tell when the list changes.</param>
            private readonly Dictionary<TreeGenus, int[]>? _byGenus;

            /// <summary>The list's trees (not bushes) of a genus; null when the list is known by class only.</summary>
            public int[]? OfGenus(TreeGenus genus) => _byGenus == null ? null : _byGenus.TryGetValue(genus, out int[]? named) ? named : Array.Empty<int>();

            /// <summary>
            /// A species weighing less than this share of its pool's heaviest is not planted by climate at all: it stands
            /// only where the map names it. A rare species still leads a stand somewhere, and a stand of cherry blossom
            /// or cactus is seen from across the map (pink clumps in Davis, 2026-12-02).
            /// </summary>
            internal const double RareShare = 0.08;

            public Pools(object key, IReadOnlyList<TreeClass> list, double[] weights, bool warm, TreeGenus[]? genera = null)
            {
                List = key;
                int[] eligible = Enumerable.Range(0, list.Count).Where(i => weights[i] > 0).ToArray();
                if (eligible.Length == 0) throw new InvalidOperationException("No species in the catalogue can grow in this biome.");
                if (genera != null)
                    _byGenus = eligible.Where(i => list[i] != TreeClass.Bush).GroupBy(i => genera[i]).ToDictionary(g => g.Key, g => g.ToArray());
                int[] Of(params TreeClass[] classes) =>
                    eligible.Where(i => classes.Contains(list[i]) && (list[i] != TreeClass.Palm || warm)).ToArray();
                int[] First(params int[][] options) => options.FirstOrDefault(o => o.Length > 0) ?? eligible;
                // Palms join the broadleaf stands where the place is warm.
                int[] broadleaf = Of(TreeClass.Broadleaf, TreeClass.Palm), conifer = Of(TreeClass.Conifer), fruit = Of(TreeClass.Fruit),
                    bush = Of(TreeClass.Bush), trees = Of(TreeClass.Broadleaf, TreeClass.Palm, TreeClass.Conifer, TreeClass.Fruit);
                _byClass = new int[5][];
                _byClass[(int)TreeClass.Broadleaf] = First(broadleaf, conifer, trees);
                _byClass[(int)TreeClass.Palm] = _byClass[(int)TreeClass.Broadleaf];
                _byClass[(int)TreeClass.Conifer] = First(conifer, broadleaf, trees);
                _byClass[(int)TreeClass.Fruit] = First(fruit, broadleaf, trees);
                _byClass[(int)TreeClass.Bush] = First(bush, trees);
                for (int k = 0; k < _byClass.Length; k++)
                {
                    int[] pool = _byClass[k];
                    double heaviest = pool.Max(i => weights[i]);
                    _byClass[k] = pool.Where(i => weights[i] >= heaviest * RareShare).ToArray();
                }
                // Weights normalised to a mean of 1 within each pool, so the stand softness means the same everywhere.
                _weights = _byClass.Select(pool =>
                {
                    double mean = pool.Average(i => weights[i]);
                    return pool.Select(i => weights[i] / mean).ToArray();
                }).ToArray();
            }

            public object List { get; }

            public (int[] Candidates, double[] Weights) For(TreeClass kind) => (_byClass[(int)kind], _weights[(int)kind]);
        }
    }
}
