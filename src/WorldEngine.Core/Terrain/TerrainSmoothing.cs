using System;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Terrain
{
    /// <summary>
    /// Tames noisy elevation data. Light uses a shorter blur on flat ground. Hills, which stand well apart
    /// from their blurred version, keep their shape. Ground that is exactly flat stays exactly flat.
    /// Adapted from Real World Maps: Overlay &amp; Builder (cs2-map-overlay, MIT), TerrainSmoothing.cs.
    /// </summary>
    public static class TerrainSmoothing
    {
        // Per level (light, strong): CS2 metres of blur on flat ground; how far (metres) ground must
        // stand from its blurred version to start and to finish keeping its detail; and a blur
        // everywhere, in source pixels.
        private static readonly double[] FlatMetres = { 60d, 220d };
        private static readonly float[] DetailFrom = { 2f, 5f };
        private static readonly float[] DetailTo = { 8f, 30f };
        private static readonly double[] SourcePixels = { 0.5d, 1.5d };
        private const double GentleBlurMetres = 10d;
        private const double GentleBlurGrade = 0.04d;
        private const double WideBlurGrade = 0.12d;

        /// <summary>Returns the smoothed grid; <paramref name="grid"/> itself is not changed.</summary>
        /// <param name="sourceSpacingMetres">Size of one source-data pixel in CS2 metres.</param>
        public static TerrainGrid Apply(TerrainGrid grid, Smoothing level, double sourceSpacingMetres) =>
            Apply(grid, level, sourceSpacingMetres, preserveLowRelief: level == Smoothing.Light);

        // Sample broad slopes so a coarse raster can still keep low relief across a flat plain.
        internal static bool HasBroadFlatGround(TerrainGrid grid)
        {
            int stride = Math.Max(1, (int)Math.Round(500d / grid.GridSpacingMeters));
            double rise = GentleBlurGrade * stride * grid.GridSpacingMeters;
            int flat = 0, tested = 0;
            for (int row = stride; row < grid.Height; row += stride)
                for (int column = stride; column < grid.Width; column += stride)
                {
                    if (Math.Abs(grid[row, column] - grid[row - stride, column]) <= rise) flat++;
                    if (Math.Abs(grid[row, column] - grid[row, column - stride]) <= rise) flat++;
                    tested += 2;
                }
            return tested > 0 && flat >= 0.95d * tested;
        }

        // Strong coastal smoothing keeps the same drainage-bank reference as before.
        internal static TerrainGrid LightForDrainageBanks(TerrainGrid grid, double sourceSpacingMetres) =>
            Apply(grid, Smoothing.Light, sourceSpacingMetres, preserveLowRelief: false);

        private static TerrainGrid Apply(TerrainGrid grid, Smoothing level, double sourceSpacingMetres, bool preserveLowRelief)
        {
            if (grid == null) throw new ArgumentNullException(nameof(grid));
            if (level == Smoothing.Off) return grid;
            if (grid.Width != grid.Height) throw new ArgumentException("Smoothing needs a square grid.", nameof(grid));
            int i = level == Smoothing.Light ? 0 : 1;
            int size = grid.Width;
            double spacing = grid.GridSpacingMeters;
            float[] heights = grid.CloneValues();

            int everywhere = double.IsNaN(sourceSpacingMetres) || sourceSpacingMetres <= 0 ? 0 : (int)Math.Round(sourceSpacingMetres / spacing * SourcePixels[i]);
            if (everywhere > 0) BoxBlur(heights, size, everywhere, 2);

            int wide = Math.Max(1, (int)Math.Round(FlatMetres[i] / spacing));
            float[] flat = (float[])heights.Clone();
            BoxBlur(flat, size, wide, 2);
            float[] detail = new float[heights.Length];
            Parallel.For(0, heights.Length, k => detail[k] = Math.Abs(heights[k] - flat[k]));
            BoxBlur(detail, size, Math.Max(1, wide / 2), 1);

            float[]? gentle = null;
            if (preserveLowRelief)
            {
                gentle = (float[])heights.Clone();
                BoxBlur(gentle, size, Math.Max(1, (int)Math.Round(GentleBlurMetres / spacing)), 2);
            }

            float from = DetailFrom[i], span = DetailTo[i] - from;
            Parallel.For(0, heights.Length, k =>
            {
                float t = (detail[k] - from) / span;
                t = t < 0f ? 0f : t > 1f ? 1f : t;
                float background = flat[k];
                if (gentle != null)
                {
                    // Measure the surrounding grade on the wide blur so a levee's face can still keep its crest.
                    int row = k / size, column = k % size;
                    int left = Math.Max(0, column - 1), right = Math.Min(size - 1, column + 1);
                    int top = Math.Max(0, row - 1), bottom = Math.Min(size - 1, row + 1);
                    double east = (flat[row * size + right] - flat[row * size + left]) / ((right - left) * spacing);
                    double south = (flat[bottom * size + column] - flat[top * size + column]) / ((bottom - top) * spacing);
                    double slope = Math.Sqrt(east * east + south * south);
                    float weight = (float)Math.Max(0d, Math.Min(1d, (WideBlurGrade - slope) / (WideBlurGrade - GentleBlurGrade)));
                    background += (gentle[k] - background) * (weight * weight * (3f - 2f * weight));
                }
                heights[k] = background + (heights[k] - background) * (t * t * (3f - 2f * t));
            });
            return new TerrainGrid(size, size, spacing, heights);
        }

        /// <summary>Separable running-sum box blur; two passes look close to a Gaussian.</summary>
        internal static void BoxBlur(float[] data, int size, int radius, int passes, CancellationToken token = default)
        {
            var options = new ParallelOptions { CancellationToken = token };
            for (int pass = 0; pass < passes; pass++)
            {
                Parallel.For(0, size, options, () => new float[size], (row, _, line) => { BlurLine(data, row * size, 1, size, radius, line); return line; }, _ => { });
                Parallel.For(0, size, options, () => new float[size], (column, _, line) => { BlurLine(data, column, size, size, radius, line); return line; }, _ => { });
            }
        }

        private static void BlurLine(float[] data, int start, int step, int count, int radius, float[] line)
        {
            for (int i = 0; i < count; i++) line[i] = data[start + i * step];
            // Summed and divided in double so that a run of equal heights comes back exactly equal.
            double sum = 0d;
            int width = 2 * radius + 1;
            for (int i = -radius; i <= radius; i++) sum += line[Math.Max(0, Math.Min(count - 1, i))];
            for (int i = 0; i < count; i++)
            {
                data[start + i * step] = (float)(sum / width);
                sum += line[Math.Min(count - 1, i + radius + 1)] - line[Math.Max(0, i - radius)];
            }
        }
    }
}
