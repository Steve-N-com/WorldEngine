using System;
using System.Threading.Tasks;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Water
{
    /// <summary>
    /// Shapes the land around the sea. Elevation data is flat near 0 m over the sea, which would
    /// leave only a film of water, so the sea gets a floor that deepens away from the shore; land
    /// on a coast that the data puts at or below sea level is lifted just above it, so the game's
    /// sea does not flood it; and low rivers that open into the sea become part of it instead of
    /// being held back by a dam of lifted land. Approach and depths after Real World Maps: Overlay
    /// &amp; Builder (MapOverlay/Lakes.cs, MIT).
    /// </summary>
    public static class SeaShaping
    {
        /// <summary>River areas lower than this (real metres) that touch the sea join it: the data over city rivers often reads a few metres high.</summary>
        public const float RiverMouthMaximumHeightMetres = 14f;

        /// <summary>Sea depth at the shoreline, in metres.</summary>
        public const float ShoreDepthMetres = 2f;

        /// <summary>Depth gained per metre away from the shore.</summary>
        public const float FloorSlope = 0.05f;

        public const float MaximumDepthMetres = 25f;

        /// <summary>Coastal land below this height is squeezed into 1 to 2 m above sea level.</summary>
        public const float LowLandMetres = 2f;

        /// <summary>
        /// The sea cells: every ocean cell, plus river cells (rivers and docks) joined to the ocean
        /// through river cells whose ground is below <see cref="RiverMouthMaximumHeightMetres"/>.
        /// <paramref name="groundHeight"/> gives a cell's real height; when it is null no river joins.
        /// </summary>
        public static bool[] MarkSea(WaterClass[] classes, int resolution, Func<int, float>? groundHeight)
        {
            if (classes == null || classes.Length != checked(resolution * resolution)) throw new ArgumentException("classes");
            int n = resolution;
            var sea = new bool[classes.Length];
            var queue = new int[classes.Length];
            int head = 0, tail = 0;
            for (int i = 0; i < classes.Length; i++)
                if (classes[i] == WaterClass.Ocean)
                {
                    sea[i] = true;
                    queue[tail++] = i;
                }
            if (groundHeight == null) return sea;
            while (head < tail)
            {
                int c = queue[head++];
                int r = c / n, k = c % n;
                if (k > 0) Visit(c - 1);
                if (k < n - 1) Visit(c + 1);
                if (r > 0) Visit(c - n);
                if (r < n - 1) Visit(c + n);
            }
            return sea;

            void Visit(int v)
            {
                if (sea[v] || classes[v] != WaterClass.River) return;
                float h = groundHeight(v);
                if (!(h < RiverMouthMaximumHeightMetres)) return;
                sea[v] = true;
                queue[tail++] = v;
            }
        }

        /// <summary>
        /// The terrain with the sea floor carved under every sea sample and coastal land lifted above
        /// sea level. Heights are real metres; the sea mask is <paramref name="resolution"/> cells
        /// per side over the same square as the grid, row 0 north.
        /// </summary>
        public static TerrainGrid Carve(TerrainGrid grid, bool[] sea, int resolution, CoastMask? fineSea = null)
        {
            if (grid == null) throw new ArgumentNullException(nameof(grid));
            if (sea == null || sea.Length != checked(resolution * resolution)) throw new ArgumentException("sea");
            int n = resolution;
            CoastMask fine = fineSea ?? CoastMask.FromCells(sea, n, 1);
            if (fine.Resolution % n != 0) throw new ArgumentException("The fine sea must be a whole multiple of the sea mask.", nameof(fineSea));
            int factor = fine.Resolution / n;
            double cellMetres = grid.GridSpacingMeters * (grid.Width - 1) / n, pixelMetres = cellMetres / factor;
            float[] shoreDistance = GridDistance.ToNearestSeed(n, i => !sea[i]);
            bool[] nearShore = NearShore(fine, n, factor);
            var values = new float[checked(grid.Width * grid.Height)];
            // A sample at (row, column) lies row * spacing south of the north edge.
            double cellsPerSample = grid.GridSpacingMeters / cellMetres, pixelsPerSample = grid.GridSpacingMeters / pixelMetres;
            int last = fine.Resolution - 1;
            Parallel.For(0, grid.Height, row =>
            {
                int cellRow = Math.Min(n - 1, (int)Math.Floor(row * cellsPerSample));
                double v = row * pixelsPerSample;
                int pixelRow = Math.Min(last, (int)Math.Floor(v));
                for (int column = 0; column < grid.Width; column++)
                {
                    int cell = cellRow * n + Math.Min(n - 1, (int)Math.Floor(column * cellsPerSample));
                    double u = column * pixelsPerSample;
                    bool isSea = fine[pixelRow, Math.Min(last, (int)Math.Floor(u))];
                    // Metres to the mapped shore; only the band next to it needs the exact distance.
                    float shore = nearShore[cell] ? (float)(DistanceToOther(fine, u, v, isSea) * pixelMetres) : float.MaxValue;
                    if (float.IsInfinity(shore)) shore = float.MaxValue;
                    float h = grid[row, column];
                    if (isSea)
                    {
                        float depth = (float)Math.Min(MaximumDepthMetres, ShoreDepthMetres + shoreDistance[cell] * cellMetres * FloorSlope);
                        depth = Math.Min(depth, WaterlineDepthMetres + shore * ShoreRamp);
                        h = Math.Min(h, -depth);
                    }
                    else if (h < LowLandMetres)
                    {
                        // The data dips below zero over reclaimed land and fills: that is still dry land.
                        h = 1f + Math.Max(0f, h) / 2f;
                        h = Math.Min(h, WaterlineHeightMetres + shore * ShoreRamp);
                    }
                    else if (shore < float.MaxValue)
                    {
                        // Higher land at the shore rises from the waterline in proportion to its
                        // distance from the mapped shore. A bank left at its full height next to the
                        // sea is a wall between two height samples, and along a shore that runs
                        // diagonally that wall follows the 3.5 m samples in steps: teeth every few
                        // metres along every cliff (Monaco's Rocher; seen in the game 2026-11-30).
                        // Heights by distance put every contour of the bank parallel to the shore.
                        // The rise steepens without limit towards the end of the search distance: a
                        // plain ramp ended there in a second wall on cliffs higher than it reaches
                        // (Cap-d'Ail, 60 m: a stepped wall 21 m inland and Avenue Raymond Poincaré
                        // left 15 m in the air), and land that far from the sea keeps its height.
                        double part = shore / (ShoreSearch * pixelMetres);
                        if (part < 1d) h = Math.Min(h, (float)(WaterlineHeightMetres + shore * CliffRamp / (1d - part)));
                    }
                    values[row * grid.Width + column] = h;
                }
            });
            return new TerrainGrid(grid.Width, grid.Height, grid.GridSpacingMeters, values);
        }

        /// <summary>Sea depth right at the mapped shoreline: the sea floor starts here and deepens <see cref="ShoreRamp"/> per metre.</summary>
        public const float WaterlineDepthMetres = 1f;

        /// <summary>Height of lifted low land right at the shoreline, rising <see cref="ShoreRamp"/> per metre inland.</summary>
        public const float WaterlineHeightMetres = 0.5f;

        /// <summary>
        /// Metres of height per metre from the shoreline on both sides. Heights in proportion to the
        /// distance from the mapped shore put the game's sea-level line (it interpolates between the
        /// 3.5 m height samples) on the mapped shore instead of on a sample or cell edge.
        /// </summary>
        public const float ShoreRamp = 1f;

        /// <summary>
        /// Rise, metres per metre, of land right at the shoreline, steepening inland until it is
        /// without limit at <see cref="ShoreSearch"/>: a bank of 20 m stands back 8 m, two height
        /// samples, which is what lets the game draw its face without steps; a quay of 3 m loses
        /// its first metre and a half.
        /// </summary>
        public const float CliffRamp = 1.5f;

        /// <summary>
        /// How far, in fine pixels, the shoreline is looked for around a sample: 21 m at the 1.75 m
        /// pixels of the coast mask. Land farther from the sea is not touched.
        /// </summary>
        private const int ShoreSearch = 12;

        /// <summary>
        /// The sea at the fine mask's resolution: the mapped water polygons in sea cells, and in dry
        /// cells next to the sea (the polygon reaches into a cell whose centre it misses). Lakes and
        /// rivers of inland cells stay out. Sea cells where no polygon pixel lies become land.
        /// </summary>
        public static CoastMask FineSea(bool[] sea, WaterClass[] classes, int n, CoastMask water)
        {
            if (sea == null || sea.Length != checked(n * n)) throw new ArgumentException("sea");
            if (classes == null || classes.Length != sea.Length) throw new ArgumentException("classes");
            if (water == null || water.Resolution % n != 0) throw new ArgumentException("water");
            int factor = water.Resolution / n, size = water.Resolution;
            var fine = new CoastMask(size);
            // Rows of the same 64-pixel words are written by one thread at a time: whole rows per thread.
            Parallel.For(0, size, r =>
            {
                int cellRow = r / factor;
                for (int c = 0; c < size; c++)
                {
                    if (!water.AnyInWord(r, c)) { c |= 63; continue; }
                    if (!water[r, c]) continue;
                    int cell = cellRow * n + c / factor;
                    if (sea[cell] || (classes[cell] == WaterClass.None && NextToSea(sea, n, cell))) fine.Set(r, c);
                }
            });
            return fine;
        }

        private static bool NextToSea(bool[] sea, int n, int cell)
        {
            int r = cell / n, c = cell % n;
            for (int dr = -1; dr <= 1; dr++)
                for (int dc = -1; dc <= 1; dc++)
                {
                    int rr = r + dr, cc = c + dc;
                    if (rr >= 0 && rr < n && cc >= 0 && cc < n && sea[rr * n + cc]) return true;
                }
            return false;
        }

        /// <summary>Cells within reach of a fine shoreline: a mixed cell, or unlike cells, within the search distance.</summary>
        private static bool[] NearShore(CoastMask fine, int n, int factor)
        {
            // 0 all land, 1 all sea, 2 mixed.
            var state = new byte[n * n];
            Parallel.For(0, n, r =>
            {
                for (int c = 0; c < n; c++)
                {
                    int count = 0;
                    for (int y = r * factor; y < (r + 1) * factor; y++)
                        for (int x = c * factor; x < (c + 1) * factor; x++)
                            if (fine[y, x]) count++;
                    state[r * n + c] = (byte)(count == 0 ? 0 : count == factor * factor ? 1 : 2);
                }
            });
            int reach = (ShoreSearch + factor - 1) / factor;
            var near = new bool[n * n];
            Parallel.For(0, n, r =>
            {
                for (int c = 0; c < n; c++)
                {
                    bool land = false, water = false, mixed = false;
                    for (int rr = Math.Max(0, r - reach); rr <= Math.Min(n - 1, r + reach) && !mixed; rr++)
                        for (int cc = Math.Max(0, c - reach); cc <= Math.Min(n - 1, c + reach); cc++)
                        {
                            byte s = state[rr * n + cc];
                            if (s == 2) { mixed = true; break; }
                            if (s == 0) land = true; else water = true;
                        }
                    near[r * n + c] = mixed || (land && water);
                }
            });
            return near;
        }

        /// <summary>Distance in pixels from the point (u, v), in pixel units, to the nearest pixel unlike <paramref name="isSea"/>; infinity when none lies within the search distance.</summary>
        private static double DistanceToOther(CoastMask fine, double u, double v, bool isSea)
        {
            int size = fine.Resolution;
            int pu = Math.Min(size - 1, (int)Math.Floor(u)), pv = Math.Min(size - 1, (int)Math.Floor(v));
            double best = double.PositiveInfinity;
            int bestX = 0, bestY = 0;
            for (int y = Math.Max(0, pv - ShoreSearch); y <= Math.Min(size - 1, pv + ShoreSearch); y++)
                for (int x = Math.Max(0, pu - ShoreSearch); x <= Math.Min(size - 1, pu + ShoreSearch); x++)
                {
                    if (fine[y, x] == isSea) continue;
                    double ex = Math.Max(0d, Math.Max(x - u, u - (x + 1))), ey = Math.Max(0d, Math.Max(y - v, v - (y + 1)));
                    double d = Math.Sqrt(ex * ex + ey * ey);
                    if (d < best) { best = d; bestX = x; bestY = y; }
                }
            if (!(best <= ShoreSearch)) return double.PositiveInfinity;
            return Math.Max(0d, AlongFittedShore(fine, u, v, isSea, bestX, bestY, best));
        }

        /// <summary>How far around the nearest shore pixel, in pixels, the shore's line is fitted.</summary>
        private const int FitReach = 3;

        /// <summary>The fitted distance may differ from the distance to the nearest pixel by at most this, in pixels: corners and thin piers keep their shape.</summary>
        private const double FitTolerance = 0.75;

        /// <summary>
        /// The distance from (u, v) to the shore as a straight line fitted through the shore's
        /// pixel edges near its nearest point. The mask draws a diagonal shore as a staircase, and
        /// the distance to a staircase ripples by half a pixel along it: with the bank's height in
        /// proportion to that distance, the ripples stood on every cliff as teeth 3.5 m apart.
        /// The edges' midpoints lie on the real line, so the distance to a line through them does
        /// not ripple. Kept within <see cref="FitTolerance"/> of the distance to the nearest pixel.
        /// </summary>
        private static double AlongFittedShore(CoastMask fine, double u, double v, bool isSea, int nearX, int nearY, double nearest)
        {
            int size = fine.Resolution;
            double sx = 0d, sy = 0d, sxx = 0d, sxy = 0d, syy = 0d;
            int count = 0;
            void Edge(double ex, double ey)
            {
                sx += ex; sy += ey; sxx += ex * ex; sxy += ex * ey; syy += ey * ey; count++;
            }
            for (int y = Math.Max(0, nearY - FitReach); y <= Math.Min(size - 1, nearY + FitReach); y++)
                for (int x = Math.Max(0, nearX - FitReach); x <= Math.Min(size - 1, nearX + FitReach); x++)
                {
                    if (fine[y, x] == isSea) continue;
                    // The midpoint of each side this unlike pixel shares with a like one.
                    if (x > 0 && fine[y, x - 1] == isSea) Edge(x, y + 0.5);
                    if (x < size - 1 && fine[y, x + 1] == isSea) Edge(x + 1d, y + 0.5);
                    if (y > 0 && fine[y - 1, x] == isSea) Edge(x + 0.5, y);
                    if (y < size - 1 && fine[y + 1, x] == isSea) Edge(x + 0.5, y + 1d);
                }
            if (count < 3) return nearest;
            double mx = sx / count, my = sy / count;
            double cxx = sxx / count - mx * mx, cxy = sxy / count - mx * my, cyy = syy / count - my * my;
            // The line's direction is the edges' main axis; the distance is measured across it.
            double angle = 0.5 * Math.Atan2(2d * cxy, cxx - cyy);
            double nx = -Math.Sin(angle), ny = Math.Cos(angle);
            double fitted = Math.Abs((u - mx) * nx + (v - my) * ny);
            return Math.Max(nearest - FitTolerance, Math.Min(nearest + FitTolerance, fitted));
        }
    }
}
