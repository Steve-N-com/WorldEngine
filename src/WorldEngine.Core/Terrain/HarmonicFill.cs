using System;
using System.Threading;
using System.Threading.Tasks;

namespace WorldEngine.Core.Terrain
{
    /// <summary>
    /// Fills the missing (NaN) cells of a square grid with the membrane through the cells around
    /// them: the discrete harmonic interpolation, where each filled cell is the mean of its four
    /// neighbours. Known cells are never changed. A harmonic fill has no peak or pit inside a gap,
    /// so it never rises above, or sinks below, the cells around it, and it meets them without a
    /// step. The grid edge holds no value: the fill runs level across it.
    /// Solved by multigrid: a coarse-to-fine start, then V-cycles until no cell moves more than
    /// <see cref="Tolerance"/>.
    /// </summary>
    internal static class HarmonicFill
    {
        private const int CoarsestSize = 8;
        private const int CoarsestSweeps = 100;
        private const int Smoothing = 2;
        internal static int MaximumCycles = 12;
        /// <summary>A V-cycle that moves no cell more than this ends the solve (metres for heights).</summary>
        internal static float Tolerance = 0.001f;

        /// <summary>Fills every NaN cell of <paramref name="values"/>; returns false when there was no known cell to fill from.</summary>
        internal static bool Fill(float[] values, int size, CancellationToken token = default) => Fill(values, size, out _, token);

        internal static bool Fill(float[] values, int size, out int cycles, CancellationToken token = default)
        {
            if (values.Length != checked(size * size)) throw new ArgumentException("The grid must hold size x size cells.", nameof(values));
            cycles = 0;
            var unknown = new bool[values.Length];
            bool any = false, gaps = false;
            for (int i = 0; i < values.Length; i++)
            {
                unknown[i] = float.IsNaN(values[i]);
                any |= !unknown[i];
                gaps |= unknown[i];
            }
            if (!any) return false;
            if (!gaps) return true;

            Start(values, unknown, size, token);
            while (cycles < MaximumCycles)
            {
                cycles++;
                if (Cycle(values, null, unknown, size, token) <= Tolerance) break;
            }
            return true;
        }

        /// <summary>A first guess: each coarser grid averages the known cells under it and is solved first.</summary>
        private static void Start(float[] v, bool[] unknown, int n, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (n <= CoarsestSize)
            {
                double sum = 0;
                int count = 0;
                for (int i = 0; i < v.Length; i++) if (!unknown[i]) { sum += v[i]; count++; }
                float mean = count == 0 ? 0f : (float)(sum / count);
                for (int i = 0; i < v.Length; i++) if (unknown[i]) v[i] = mean;
                Smooth(v, null, unknown, n, CoarsestSweeps, token);
                return;
            }
            int m = (n + 1) / 2;
            var coarse = new float[m * m];
            var coarseUnknown = new bool[m * m];
            Parallel.For(0, m, new ParallelOptions { CancellationToken = token }, row =>
            {
                for (int col = 0; col < m; col++)
                {
                    double sum = 0;
                    int count = 0;
                    for (int r = 2 * row; r < Math.Min(n, 2 * row + 2); r++)
                        for (int c = 2 * col; c < Math.Min(n, 2 * col + 2); c++)
                        {
                            int i = r * n + c;
                            if (!unknown[i]) { sum += v[i]; count++; }
                        }
                    int k = row * m + col;
                    coarseUnknown[k] = count == 0;
                    coarse[k] = count > 0 ? (float)(sum / count) : 0f;
                }
            });
            Start(coarse, coarseUnknown, m, token);
            Prolong(coarse, m, v, unknown, n, add: false, token);
            Smooth(v, null, unknown, n, Smoothing, token);
        }

        /// <summary>
        /// One V-cycle on the unknown cells of <paramref name="x"/> for (neighbour count) x_i - (sum of
        /// neighbours) = f_i (f is zero when null); known cells hold their values. Returns the largest
        /// change of a cell.
        /// </summary>
        private static float Cycle(float[] x, float[]? f, bool[] unknown, int n, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (n <= CoarsestSize)
            {
                float[] before = (float[])x.Clone();
                Smooth(x, f, unknown, n, CoarsestSweeps, token);
                float change = 0;
                for (int i = 0; i < x.Length; i++) change = Math.Max(change, Math.Abs(x[i] - before[i]));
                return change;
            }
            float[] start = (float[])x.Clone();
            Smooth(x, f, unknown, n, Smoothing, token);

            // The residual, summed over each 2 x 2 block, is the coarse right-hand side. A block with
            // a known cell is held at zero correction: the coarse grid only reaches into the gaps
            // (holding partly known blocks open leaves coarse regions with no known cell, which drift).
            int m = (n + 1) / 2;
            var coarseF = new float[m * m];
            var coarseUnknown = new bool[m * m];
            Parallel.For(0, m, new ParallelOptions { CancellationToken = token }, row =>
            {
                for (int col = 0; col < m; col++)
                {
                    float sum = 0;
                    bool open = true;
                    for (int r = 2 * row; r < Math.Min(n, 2 * row + 2) && open; r++)
                        for (int c = 2 * col; c < Math.Min(n, 2 * col + 2); c++)
                        {
                            int i = r * n + c;
                            if (!unknown[i]) { open = false; break; }
                            sum += Residual(x, f, n, r, c);
                        }
                    coarseF[row * m + col] = open ? sum : 0f;
                    coarseUnknown[row * m + col] = open;
                }
            });
            var correction = new float[m * m];
            Cycle(correction, coarseF, coarseUnknown, m, token);
            Prolong(correction, m, x, unknown, n, add: true, token);
            Smooth(x, f, unknown, n, Smoothing, token);

            float largest = 0;
            for (int i = 0; i < x.Length; i++)
                if (unknown[i]) largest = Math.Max(largest, Math.Abs(x[i] - start[i]));
            return largest;
        }

        private static float Residual(float[] x, float[]? f, int n, int row, int col)
        {
            int i = row * n + col;
            float sum = f == null ? 0f : f[i];
            int count = 0;
            if (col > 0) { sum += x[i - 1]; count++; }
            if (col < n - 1) { sum += x[i + 1]; count++; }
            if (row > 0) { sum += x[i - n]; count++; }
            if (row < n - 1) { sum += x[i + n]; count++; }
            return sum - count * x[i];
        }

        /// <summary>Sets (or adds to) each unknown fine cell the coarse grid's value, bilinearly between coarse cell centres.</summary>
        private static void Prolong(float[] coarse, int m, float[] fine, bool[] unknown, int n, bool add, CancellationToken token)
        {
            Parallel.For(0, n, new ParallelOptions { CancellationToken = token }, row =>
            {
                double y = Math.Max(0, Math.Min(m - 1, (row + 0.5) / 2 - 0.5));
                int r0 = Math.Min((int)y, m - 2), r1 = r0 + 1;
                double fy = y - r0;
                for (int col = 0; col < n; col++)
                {
                    int i = row * n + col;
                    if (!unknown[i]) continue;
                    double x = Math.Max(0, Math.Min(m - 1, (col + 0.5) / 2 - 0.5));
                    int c0 = Math.Min((int)x, m - 2), c1 = c0 + 1;
                    double fx = x - c0;
                    double top = coarse[r0 * m + c0] + (coarse[r0 * m + c1] - coarse[r0 * m + c0]) * fx;
                    double bottom = coarse[r1 * m + c0] + (coarse[r1 * m + c1] - coarse[r1 * m + c0]) * fx;
                    float value = (float)(top + (bottom - top) * fy);
                    fine[i] = add ? fine[i] + value : value;
                }
            });
        }

        /// <summary>Red-black Gauss-Seidel on the unknown cells.</summary>
        private static void Smooth(float[] x, float[]? f, bool[] unknown, int n, int sweeps, CancellationToken token)
        {
            var options = new ParallelOptions { CancellationToken = token };
            for (int sweep = 0; sweep < sweeps; sweep++)
                for (int colour = 0; colour < 2; colour++)
                {
                    int parity = colour;
                    Parallel.For(0, n, options, row =>
                    {
                        int rowStart = row * n;
                        for (int col = (row + parity) & 1; col < n; col += 2)
                        {
                            int i = rowStart + col;
                            if (!unknown[i]) continue;
                            float sum = f == null ? 0f : f[i];
                            int count = 0;
                            if (col > 0) { sum += x[i - 1]; count++; }
                            if (col < n - 1) { sum += x[i + 1]; count++; }
                            if (row > 0) { sum += x[i - n]; count++; }
                            if (row < n - 1) { sum += x[i + n]; count++; }
                            x[i] = sum / count;
                        }
                    });
                }
        }
    }
}
