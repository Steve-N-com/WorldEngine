using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Trees
{
    /// <summary>
    /// Scatters trees on a jittered grid over the playable area: one spot per grid cell, moved at
    /// random within its cell so trees do not line up, kept where the ground says trees grow and
    /// no <see cref="KeepClear"/> area forbids it. Above the cap the spots are thinned evenly, by a
    /// random key per spot that does not depend on where it is. Everything follows from the inputs,
    /// so the same request gives the same trees. The jittered grid and the share of spots left
    /// empty follow Real World Maps: Overlay &amp; Builder (MapOverlay/Trees.cs, MIT).
    /// </summary>
    public static class TreeScatter
    {
        /// <summary>Share of tree-cover spots that get a tree: the gaps make forests look natural.</summary>
        public const double TreeCoverShare = 0.85;

        /// <summary>Share of park spots that get a tree: parks are mostly lawn with trees scattered on it.</summary>
        public const double ParkShare = 0.3;

        /// <summary>Trees a hectare on park lawns: the share at the Medium spacing (16 m), so a finer spacing makes forests
        /// denser without turning lawns into woods (the owner, Aldrich Park in Irvine at High, 2026-12-10).</summary>
        public const double ParkTreesPerHectare = ParkShare * 10000d / (16d * 16d);

        /// <summary>Trees a hectare in a park's groves (satellite tree cover inside a mapped park): large trees standing apart
        /// over lawn, not forest.</summary>
        public const double ParkGroveTreesPerHectare = 100d;

        /// <summary>Share of park spots that get a tree at a spacing: <see cref="ParkShare"/>, or less where the spacing
        /// would put more than <see cref="ParkTreesPerHectare"/> on the lawns.</summary>
        public static double ParkShareAt(double spacing) => Math.Min(ParkShare, ParkTreesPerHectare * spacing * spacing / 10000d);

        /// <summary>Share of the tree-cover trees inside a park that are kept at a spacing, for about
        /// <see cref="ParkGroveTreesPerHectare"/> in its groves; 1 at the Medium and Low spacings.</summary>
        public static double ParkGroveKeep(double spacing) => Math.Min(1d, ParkGroveTreesPerHectare * spacing * spacing / 10000d / TreeCoverShare);

        /// <summary>Share of orchard spots that get a tree.</summary>
        public const double OrchardShare = 0.85;

        /// <summary>Game metres between trees at a density.</summary>
        public static double Spacing(TreeDensity density) =>
            density == TreeDensity.Low ? 24d : density == TreeDensity.High ? 6d : 16d;

        /// <summary>The most trees an Import places at a density.</summary>
        public static int Cap(TreeDensity density) =>
            density == TreeDensity.Low ? 250000 : density == TreeDensity.High ? 1500000 : 500000;

        /// <param name="mapSizeMetres">Width of the playable area in CS2 metres.</param>
        /// <param name="ground">What grows at a point (CS2 metres from the centre), or null where no tree belongs. Called from several threads.</param>
        public static ScatterResult Scatter(double mapSizeMetres, double spacing, int cap, Func<double, double, TreeOrigin?> ground,
            IReadOnlyList<KeepClear> keepClear, bool warmClimate, CancellationToken token)
        {
            if (!(mapSizeMetres > 0) || !(spacing > 0)) throw new ArgumentOutOfRangeException(nameof(spacing));
            if (cap < 0) throw new ArgumentOutOfRangeException(nameof(cap));
            if (ground == null) throw new ArgumentNullException(nameof(ground));
            keepClear ??= new KeepClear[0];

            int side = (int)Math.Floor(mapSizeMetres / spacing);
            double half = mapSizeMetres / 2d;
            var rows = new Row[side];
            Parallel.For(0, side, new ParallelOptions { CancellationToken = token }, row =>
            {
                var r = new Row(keepClear.Count);
                for (int col = 0; col < side; col++)
                {
                    uint h = Mix((uint)col * 0x9E3779B1u ^ Mix((uint)row + 0x7F4A7C15u));
                    double x = -half + (col + Unit(h)) * spacing;
                    uint h2 = Mix(h ^ 0x85EBCA6Bu);
                    double z = half - (row + Unit(h2)) * spacing;
                    TreeOrigin? origin = ground(x, z);
                    if (origin == null) continue;
                    uint h3 = Mix(h2 ^ 0xC2B2AE35u);
                    if (Unit(h3) >= Share(origin.Value, spacing)) continue;
                    int blocked = -1;
                    for (int k = 0; k < keepClear.Count && blocked < 0; k++) if (keepClear[k].Contains(x, z)) blocked = k;
                    if (blocked >= 0)
                    {
                        r.KeptClear[blocked]++;
                        continue;
                    }
                    r.X.Add((float)x);
                    r.Z.Add((float)z);
                    r.Origins.Add(origin.Value);
                    r.Seeds.Add(Mix(h3 ^ 0x27D4EB2Fu));
                    r.ThinKeys.Add(Mix(h3 ^ 0x165667B1u));
                }
                rows[row] = r;
            });

            int candidates = 0;
            var keptClear = new int[keepClear.Count];
            foreach (Row r in rows)
            {
                candidates += r.X.Count;
                for (int k = 0; k < keptClear.Length; k++) keptClear[k] += r.KeptClear[k];
            }

            // Thinning: keep the spots with the smallest keys. The keys are random and unrelated to
            // position, so every part of the map loses the same share.
            uint threshold = uint.MaxValue;
            int atThreshold = int.MaxValue;
            if (candidates > cap)
            {
                var keys = new uint[candidates];
                int n = 0;
                foreach (Row r in rows) foreach (uint key in r.ThinKeys) keys[n++] = key;
                Array.Sort(keys);
                if (cap == 0) { threshold = 0; atThreshold = 0; }
                else
                {
                    threshold = keys[cap - 1];
                    // Spots sharing the threshold key are taken in grid order until the cap is reached.
                    int below = Array.BinarySearch(keys, 0, cap, threshold);
                    while (below > 0 && keys[below - 1] == threshold) below--;
                    atThreshold = cap - below;
                }
            }

            int count = Math.Min(candidates, cap);
            var xs = new float[count];
            var zs = new float[count];
            var seeds = new uint[count];
            var origins = new TreeOrigin[count];
            int i = 0;
            foreach (Row r in rows)
                for (int j = 0; j < r.X.Count; j++)
                {
                    uint key = r.ThinKeys[j];
                    if (key > threshold) continue;
                    if (key == threshold && candidates > cap)
                    {
                        if (atThreshold == 0) continue;
                        atThreshold--;
                    }
                    xs[i] = r.X[j]; zs[i] = r.Z[j]; seeds[i] = r.Seeds[j]; origins[i] = r.Origins[j];
                    i++;
                }
            return new ScatterResult(new TreesPlan(xs, zs, seeds, origins, warmClimate), candidates, keptClear);
        }

        /// <summary>A well-mixed 32-bit hash (the MurmurHash3 finaliser).</summary>
        public static uint Mix(uint h)
        {
            h ^= h >> 16;
            h *= 0x85EBCA6Bu;
            h ^= h >> 13;
            h *= 0xC2B2AE35u;
            h ^= h >> 16;
            return h;
        }

        private static double Unit(uint h) => h / 4294967296d;

        private static double Share(TreeOrigin origin, double spacing) =>
            origin == TreeOrigin.Park ? ParkShareAt(spacing) : origin == TreeOrigin.Orchard ? OrchardShare : TreeCoverShare;

        private sealed class Row
        {
            public Row(int keepClear) { KeptClear = new int[keepClear]; }
            public readonly List<float> X = new List<float>();
            public readonly List<float> Z = new List<float>();
            public readonly List<uint> Seeds = new List<uint>();
            public readonly List<uint> ThinKeys = new List<uint>();
            public readonly List<TreeOrigin> Origins = new List<TreeOrigin>();
            public readonly int[] KeptClear;
        }
    }

    /// <summary>The scattered trees and what happened to the other spots.</summary>
    public sealed class ScatterResult
    {
        public ScatterResult(TreesPlan trees, int candidates, int[] keptClear)
        {
            Trees = trees; Candidates = candidates; KeptClear = keptClear;
        }

        public TreesPlan Trees { get; }

        /// <summary>Spots that would get a tree without the cap.</summary>
        public int Candidates { get; }

        /// <summary>Spots each <see cref="KeepClear"/> area removed, in the order given.</summary>
        public IReadOnlyList<int> KeptClear { get; }

        /// <summary>Spots removed by the cap.</summary>
        public int Thinned => Candidates - Trees.Count;
    }
}
