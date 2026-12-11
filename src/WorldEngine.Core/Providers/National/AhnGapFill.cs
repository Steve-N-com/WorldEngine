using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Providers.National
{
    /// <summary>How the gaps in an AHN DTM were filled, in samples, for the Import report.</summary>
    internal sealed class AhnGapFill
    {
        public int Interpolated { get; internal set; }
        public int Shifted { get; internal set; }
        public int Water { get; internal set; }
        public float WaterOffsetMetres { get; internal set; }

        /// <summary>The report clause: what filled each kind of gap.</summary>
        public string Describe()
        {
            var parts = new List<string>();
            if (Interpolated > 0)
                parts.Add(Count(Interpolated) + " samples in gaps enclosed by AHN ground (buildings, courtyards) interpolated as bare ground from the AHN heights around them");
            if (Shifted > 0)
                parts.Add(Count(Shifted) + " samples in gaps at the map edge or too large for a building from Copernicus GLO-30 (EGM2008), shifted to meet the AHN NAP heights along each gap's edge");
            if (Water > 0)
                parts.Add(Count(Water) + " gap samples under mapped water at the Copernicus GLO-30 water level, shifted by "
                    + WaterOffsetMetres.ToString("+0.00;-0.00", CultureInfo.InvariantCulture) + " m towards NAP and eased up to the AHN shore");
            return string.Join("; ", parts);
        }

        private static string Count(int samples) => samples.ToString(CultureInfo.InvariantCulture);
    }

    internal static partial class NationalTerrain
    {
        /// <summary>
        /// A gap away from the map edge whose every sample lies within this distance of AHN ground is
        /// under a building or a courtyard: the DTM holds no ground there, so the ground is
        /// interpolated. In the Rotterdam recording the farthest-reaching dry gap, a building about
        /// 200 m across, reaches 97 m from AHN ground; the only gaps away from the map edge that reach
        /// beyond 125 m are open water (228 m and 478 m). A gap wider than a 250 m building is more
        /// likely water or unmeasured land, where Copernicus holds the relief.
        /// </summary>
        internal const double MaximumEnclosedGapMetres = 125;

        /// <summary>Distance over which a water gap eases from the AHN shore down to the water level.</summary>
        private const double WaterShoreMetres = 8;

        /// <summary>
        /// Fills the gaps (NaN) in <paramref name="national"/>, sampled from the AHN DTM. The AHN samples
        /// are never changed.
        /// <list type="bullet">
        /// <item>Gaps enclosed by AHN ground (away from the map edge, every sample within
        /// <see cref="MaximumEnclosedGapMetres"/> of AHN ground) take the membrane (harmonic
        /// interpolation) through the AHN heights around them. The DTM has no heights under
        /// buildings; the membrane is the bare ground between their walls and never rises above, or
        /// sinks below, the ground around it. Copernicus would put the rooftops there.</item>
        /// <item>Other gaps (the map edge, the end of AHN coverage, large unmeasured areas) take
        /// Copernicus plus the AHN - Copernicus difference along the gap's edge, spread into the gap by
        /// the same membrane. That moves EGM2008 to NAP, takes out the rooftop bias next to the edge,
        /// and meets the AHN heights without a step.</item>
        /// <item>Gap samples under mapped water (<paramref name="water"/>, may be null) take the
        /// Copernicus water level shifted by the map's AHN - Copernicus difference over open ground,
        /// never above the ground fill, eased down from the shore over <see cref="WaterShoreMetres"/>.
        /// The water Layer reads lake and canal levels from these heights; filled quay heights would
        /// raise them onto the streets.</item>
        /// </list>
        /// </summary>
        internal static AhnGapFill FillAhnGaps(float[] national, TerrainGrid fallback, double scale, bool[]? water, CancellationToken token)
        {
            int n = fallback.Width;
            double sampleMetres = fallback.GridSpacingMeters / scale;
            var result = new AhnGapFill();
            byte[] kind = ClassifyAhnGaps(national, n, sampleMetres, out float[] reach, token);
            bool anyOpen = Array.IndexOf(kind, OpenGap) >= 0;

            // The AHN - Copernicus difference, spread from the AHN ground into the gaps.
            float[]? offset = null;
            if (anyOpen)
            {
                offset = new float[national.Length];
                for (int row = 0; row < n; row++)
                    for (int col = 0; col < n; col++)
                    {
                        int i = row * n + col;
                        offset[i] = kind[i] == MeasuredSample ? national[i] - fallback[row, col] : float.NaN;
                    }
                HarmonicFill.Fill(offset, n, token);
            }

            bool anyWater = false;
            if (water != null)
                for (int i = 0; i < national.Length && !anyWater; i++) anyWater = water[i] && kind[i] != MeasuredSample;
            float waterOffset = anyWater ? OpenGroundOffset(national, fallback, kind, sampleMetres, token) : 0f;
            result.WaterOffsetMetres = waterOffset;

            HarmonicFill.Fill(national, n, token);

            for (int row = 0; row < n; row++)
            {
                token.ThrowIfCancellationRequested();
                for (int col = 0; col < n; col++)
                {
                    int i = row * n + col;
                    if (kind[i] == MeasuredSample) continue;
                    float global = fallback[row, col];
                    float ground = kind[i] == OpenGap ? global + offset![i] : national[i];
                    if (anyWater && water![i])
                    {
                        float level = Math.Min(global + waterOffset, ground);
                        double weight = Ease((reach[i] - 1) * sampleMetres / WaterShoreMetres);
                        national[i] = (float)(ground + weight * (level - ground));
                        result.Water++;
                    }
                    else
                    {
                        national[i] = ground;
                        if (kind[i] == OpenGap) result.Shifted++; else result.Interpolated++;
                    }
                }
            }
            return result;
        }

        internal const byte MeasuredSample = 0, EnclosedGap = 2, OpenGap = 3;

        /// <summary>
        /// Each sample as <see cref="MeasuredSample"/>, <see cref="EnclosedGap"/> (a 4-connected gap away
        /// from the map edge, every sample within <see cref="MaximumEnclosedGapMetres"/> of AHN ground)
        /// or <see cref="OpenGap"/>. <paramref name="reach"/> is each sample's distance from AHN ground, in samples.
        /// </summary>
        internal static byte[] ClassifyAhnGaps(float[] national, int n, double sampleMetres, out float[] reach, CancellationToken token)
        {
            const byte unvisited = 1;
            var kind = new byte[national.Length];
            for (int i = 0; i < national.Length; i++) kind[i] = float.IsNaN(national[i]) ? unvisited : MeasuredSample;
            reach = GridDistance.ToNearestSeed(n, i => kind[i] == MeasuredSample, token);
            double maximumCells = MaximumEnclosedGapMetres / sampleMetres;
            var queue = new int[national.Length];
            int tail = 0;
            for (int start = 0; start < kind.Length; start++)
            {
                if (kind[start] != unvisited) continue;
                token.ThrowIfCancellationRequested();
                int head = tail, first = tail;
                bool edge = false;
                float farthest = 0;
                kind[start] = OpenGap;
                queue[tail++] = start;
                while (head < tail)
                {
                    int c = queue[head++];
                    int r = c / n, k = c % n;
                    if (r == 0 || k == 0 || r == n - 1 || k == n - 1) edge = true;
                    if (reach[c] > farthest) farthest = reach[c];
                    if (k > 0 && kind[c - 1] == unvisited) { kind[c - 1] = OpenGap; queue[tail++] = c - 1; }
                    if (k < n - 1 && kind[c + 1] == unvisited) { kind[c + 1] = OpenGap; queue[tail++] = c + 1; }
                    if (r > 0 && kind[c - n] == unvisited) { kind[c - n] = OpenGap; queue[tail++] = c - n; }
                    if (r < n - 1 && kind[c + n] == unvisited) { kind[c + n] = OpenGap; queue[tail++] = c + n; }
                }
                if (!edge && farthest <= maximumCells)
                    for (int q = first; q < tail; q++) kind[queue[q]] = EnclosedGap;
            }
            return kind;
        }

        /// <summary>
        /// The median AHN - Copernicus difference over AHN ground far from any gap: open land, where the
        /// surface model lies close to the ground, so the difference is mostly NAP - EGM2008 (Rotterdam:
        /// +0.19 m over the AHN ground at least 100 m from a gap). Takes the ground at least 100 m from a
        /// gap, or nearer when there is too little of it; 0 when even 12.5 m is too far.
        /// </summary>
        private static float OpenGroundOffset(float[] national, TerrainGrid fallback, byte[] kind, double sampleMetres, CancellationToken token)
        {
            const int enough = 10000, wanted = 200000;
            int n = fallback.Width;
            float[] clearance = GridDistance.ToNearestSeed(n, i => kind[i] != MeasuredSample, token);
            for (double metres = 100; metres >= 12.5; metres /= 2)
            {
                float cells = (float)(metres / sampleMetres);
                int count = 0;
                foreach (float d in clearance) if (d >= cells && d != float.MaxValue) count++;
                if (count < enough) continue;
                int stride = Math.Max(1, count / wanted), seen = 0;
                var differences = new List<float>(count / stride + 1);
                for (int row = 0; row < n; row++)
                    for (int col = 0; col < n; col++)
                    {
                        float d = clearance[row * n + col];
                        if (d < cells || d == float.MaxValue) continue;
                        if (seen++ % stride == 0) differences.Add(national[row * n + col] - fallback[row, col]);
                    }
                differences.Sort();
                return differences[differences.Count / 2];
            }
            return 0f;
        }

        private static double Ease(double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return t * t * (3 - 2 * t);
        }
    }
}
