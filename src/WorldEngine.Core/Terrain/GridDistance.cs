using System;
using System.Threading;

namespace WorldEngine.Core.Terrain
{
    internal static class GridDistance
    {
        /// <summary>Approximate distance in cells to the nearest seed, using two chamfer passes.</summary>
        internal static float[] ToNearestSeed(int n, Func<int, bool> seed, CancellationToken token = default)
        {
            const float diagonal = 1.41421356f;
            var d = new float[n * n];
            for (int i = 0; i < d.Length; i++) d[i] = seed(i) ? 0f : float.MaxValue;
            for (int r = 0; r < n; r++)
            {
                token.ThrowIfCancellationRequested();
                for (int c = 0; c < n; c++)
                {
                    int i = r * n + c;
                    if (c > 0) Relax(i, i - 1, 1f);
                    if (r > 0)
                    {
                        Relax(i, i - n, 1f);
                        if (c > 0) Relax(i, i - n - 1, diagonal);
                        if (c < n - 1) Relax(i, i - n + 1, diagonal);
                    }
                }
            }
            for (int r = n - 1; r >= 0; r--)
            {
                token.ThrowIfCancellationRequested();
                for (int c = n - 1; c >= 0; c--)
                {
                    int i = r * n + c;
                    if (c < n - 1) Relax(i, i + 1, 1f);
                    if (r < n - 1)
                    {
                        Relax(i, i + n, 1f);
                        if (c < n - 1) Relax(i, i + n + 1, diagonal);
                        if (c > 0) Relax(i, i + n - 1, diagonal);
                    }
                }
            }
            return d;

            void Relax(int i, int j, float w)
            {
                if (d[j] == float.MaxValue) return;
                float v = d[j] + w;
                if (v < d[i]) d[i] = v;
            }
        }
    }
}
