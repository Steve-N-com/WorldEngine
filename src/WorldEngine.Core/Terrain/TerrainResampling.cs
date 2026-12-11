using System;
using System.Globalization;
using System.Threading;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;

namespace WorldEngine.Core.Terrain
{
    public enum TerrainResamplingKernel { Bilinear=0, BoundedCatmullRom=1 }

    public sealed class TerrainSamplingResult
    {
        public TerrainSamplingResult(
            TerrainGrid grid,
            int initialNoData,
            int repairedNoData,
            int unresolvedNoData,
            string repairMethod,
            string coordinateTransformMethod,
            double maxTransformErrorMeters,
            TerrainResamplingKernel resamplingKernel)
        {
            Grid = grid;
            InitialNoDataCount = initialNoData;
            RepairedNoDataCount = repairedNoData;
            UnresolvedNoDataCount = unresolvedNoData;
            RepairMethod = repairMethod;
            CoordinateTransformMethod = coordinateTransformMethod;
            MaximumCoordinateTransformErrorMeters = maxTransformErrorMeters;
            ResamplingKernel = resamplingKernel;
        }

        public TerrainGrid Grid { get; }
        public int InitialNoDataCount { get; }
        public int RepairedNoDataCount { get; }
        public int UnresolvedNoDataCount { get; }
        public string RepairMethod { get; }
        public string CoordinateTransformMethod { get; }
        public double MaximumCoordinateTransformErrorMeters { get; }
        public TerrainResamplingKernel ResamplingKernel { get; }
    }

    public sealed class TerrainSampler
    {
        public const int ProductionSize = 4096;

        // The transform mesh is only an acceleration structure.  The exact 10A
        // coordinate authority remains MapCoordinateContext.  Start with the
        // proven 65x65 mesh and refine only when the independently validated
        // ellipsoidal ground error needs it.
        private const int InitialMeshCells = 64;
        private const int MaximumMeshCells = 512;
        private const double MaxApproximationErrorMeters = 0.001d;

        /// <summary>
        /// How far the coordinate mesh of a large grid may lie from the exact transform. 1 mm for the
        /// playable terrain; a coarse far-field grid may allow more.
        /// </summary>
        public double MeshToleranceMetres { get; set; } = MaxApproximationErrorMeters;

        public TerrainSamplingResult Sample(
            MapCoordinateContext context,
            TerrainRaster source,
            int width,
            int height,
            int repairRadius,
            CancellationToken token)
        {
            return Sample(context,source,width,height,repairRadius,TerrainResamplingKernel.Bilinear,token);
        }

        public TerrainSamplingResult Sample(
            MapCoordinateContext context,
            TerrainRaster source,
            int width,
            int height,
            int repairRadius,
            TerrainResamplingKernel resamplingKernel,
            CancellationToken token)
        {
            return Sample(context,source,width,height,repairRadius,resamplingKernel,null,token);
        }

        /// <summary>
        /// As above; with <paramref name="unresolvedFill"/> the samples the source has no height for, and
        /// the repair could not reach, take that height instead of failing the whole grid.
        /// </summary>
        public TerrainSamplingResult Sample(
            MapCoordinateContext context,
            TerrainRaster source,
            int width,
            int height,
            int repairRadius,
            TerrainResamplingKernel resamplingKernel,
            float? unresolvedFill,
            CancellationToken token)
        {
            if (repairRadius < 0 || repairRadius > 16)
                throw new ArgumentOutOfRangeException(nameof(repairRadius));
            var (values, initial, method, maxErr) = ReadSamples(context, source, width, height, resamplingKernel, token);

            int repaired = Repair(values, width, height, repairRadius, token);
            int unresolved = 0;
            for (int i = 0; i < values.Length; i++)
            {
                if (!float.IsNaN(values[i]))
                    continue;
                if (unresolvedFill.HasValue)
                    values[i] = unresolvedFill.Value;
                else
                    unresolved++;
            }

            if (unresolved > 0)
                throw new InvalidOperationException("Terrain contains " + unresolved + " unresolved NoData samples after bounded repair.");

            // The grid spans the CS2 footprint; every consumer (hydrology conditioning, grade profiles, water placement)
            // works in CS2 metres. Equal to the real-world spacing only at 1:1 scale.
            // Known, accepted offset: samples sit on the grid corners (spacing W / (n - 1)), while the
            // game reads its heightmap at texel centres (TerrainSystem.GetHeightData, spacing W / n).
            // The difference grows from 0 at the centre to half a texel at the edges (about 1.75 m on
            // the playable map, 7 m on the world map); every Layer plans against the same grid, so
            // they stay consistent with each other. Changing it touches every consumer of the grid.
            double spacing = context.GeometryProfile.Cs2WidthMeters / (width - 1);
            return new TerrainSamplingResult(
                new TerrainGrid(width, height, spacing, values),
                initial,
                repaired,
                unresolved,
                repairRadius == 0 ? "none" : "nearest-valid-radius-" + repairRadius,
                method,
                maxErr,
                resamplingKernel);
        }

        /// <summary>Samples a source before NoData repair so another source can supply missing heights.</summary>
        internal (float[] Values, int NoData, string Transform, double MaxError) ReadSamples(
            MapCoordinateContext context, TerrainRaster source, int width, int height,
            TerrainResamplingKernel resamplingKernel, CancellationToken token)
        {
            if (context == null)
                throw new ArgumentNullException(nameof(context));
            if (source == null)
                throw new ArgumentNullException(nameof(source));
            if (width < 2 || height < 2)
                throw new ArgumentOutOfRangeException(nameof(width));
            if (resamplingKernel != TerrainResamplingKernel.Bilinear && resamplingKernel != TerrainResamplingKernel.BoundedCatmullRom)
                throw new ArgumentOutOfRangeException(nameof(resamplingKernel));

            float[] values = new float[checked(width * height)];
            int initial = 0;
            double maxErr = 0d;
            string method;

            if (width <= 512 && height <= 512)
            {
                method = "exact-10A-per-sample";
                for (int r = 0; r < height; r++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int c = 0; c < width; c++)
                    {
                        ProjectedCoordinate p = SourceAt(context, source, c, r, width, height);
                        float v = SampleSource(source,p.X,p.Y,resamplingKernel);
                        values[r * width + c] = v;
                        if (float.IsNaN(v))
                            initial++;
                    }
                }
            }
            else
            {
                int meshCells;
                ProjectedCoordinate[,] mesh = BuildValidatedMesh(
                    context,
                    source,
                    width,
                    height,
                    token,
                    MeshToleranceMetres,
                    out meshCells,
                    out maxErr);

                method = "10A-" + (meshCells + 1).ToString(CultureInfo.InvariantCulture)
                    + "x" + (meshCells + 1).ToString(CultureInfo.InvariantCulture)
                    + "-validated-bilinear-transform-mesh";

                for (int r = 0; r < height; r++)
                {
                    token.ThrowIfCancellationRequested();
                    double gy = (double)r / (height - 1) * meshCells;
                    int cy = Math.Min(meshCells - 1, (int)Math.Floor(gy));
                    double ty = gy - cy;

                    for (int c = 0; c < width; c++)
                    {
                        double gx = (double)c / (width - 1) * meshCells;
                        int cx = Math.Min(meshCells - 1, (int)Math.Floor(gx));
                        double tx = gx - cx;

                        ProjectedCoordinate a = mesh[cy, cx];
                        ProjectedCoordinate b = mesh[cy, cx + 1];
                        ProjectedCoordinate d = mesh[cy + 1, cx];
                        ProjectedCoordinate e = mesh[cy + 1, cx + 1];
                        double x = Lerp(Lerp(a.X, b.X, tx), Lerp(d.X, e.X, tx), ty);
                        double y = Lerp(Lerp(a.Y, b.Y, tx), Lerp(d.Y, e.Y, tx), ty);
                        float v = SampleSource(source,x,y,resamplingKernel);
                        values[r * width + c] = v;
                        if (float.IsNaN(v))
                            initial++;
                    }
                }
            }

            return (values, initial, method, maxErr);
        }

        private static float SampleSource(TerrainRaster source,double x,double y,TerrainResamplingKernel kernel)
        {
            return kernel==TerrainResamplingKernel.BoundedCatmullRom?source.SampleBoundedCatmullRom(x,y):source.SampleBilinear(x,y);
        }

        private static ProjectedCoordinate[,] BuildValidatedMesh(
            MapCoordinateContext context,
            TerrainRaster source,
            int width,
            int height,
            CancellationToken token,
            double tolerance,
            out int meshCells,
            out double maxError)
        {
            double lastError = double.PositiveInfinity;
            for (int cells = InitialMeshCells; cells <= MaximumMeshCells; cells *= 2)
            {
                ProjectedCoordinate[,] mesh = BuildMesh(
                    context,
                    source,
                    width,
                    height,
                    cells,
                    token,
                    out double error);

                lastError = error;
                if (error <= tolerance)
                {
                    meshCells = cells;
                    maxError = error;
                    return mesh;
                }
            }

            throw new InvalidOperationException(
                "Terrain coordinate mesh exceeded " + (tolerance * 1000d).ToString("R", CultureInfo.InvariantCulture) + " mm validation tolerance after adaptive refinement through "
                + (MaximumMeshCells + 1).ToString(CultureInfo.InvariantCulture)
                + "x" + (MaximumMeshCells + 1).ToString(CultureInfo.InvariantCulture)
                + ": " + lastError.ToString("R", CultureInfo.InvariantCulture));
        }

        private static ProjectedCoordinate[,] BuildMesh(
            MapCoordinateContext context,
            TerrainRaster source,
            int width,
            int height,
            int meshCells,
            CancellationToken token,
            out double maxError)
        {
            var mesh = new ProjectedCoordinate[meshCells + 1, meshCells + 1];
            for (int y = 0; y <= meshCells; y++)
            {
                token.ThrowIfCancellationRequested();
                double r = (double)y / meshCells * (height - 1);
                for (int x = 0; x <= meshCells; x++)
                {
                    double c = (double)x / meshCells * (width - 1);
                    mesh[y, x] = SourceAtFractional(context, source, c, r, width, height);
                }
            }

            maxError = 0d;
            for (int y = 0; y < meshCells; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < meshCells; x++)
                {
                    double c = ((x + 0.5d) / meshCells) * (width - 1);
                    double r = ((y + 0.5d) / meshCells) * (height - 1);
                    ProjectedCoordinate exact = SourceAtFractional(context, source, c, r, width, height);
                    ProjectedCoordinate a = mesh[y, x];
                    ProjectedCoordinate b = mesh[y, x + 1];
                    ProjectedCoordinate d = mesh[y + 1, x];
                    ProjectedCoordinate e = mesh[y + 1, x + 1];
                    var approximate = new ProjectedCoordinate(
                        (a.X + b.X + d.X + e.X) / 4d,
                        (a.Y + b.Y + d.Y + e.Y) / 4d);

                    // Validate in actual WGS84 ellipsoidal ground metres.  The
                    // previous EPSG:4326 path treated one longitude degree as
                    // 111,320 m at every latitude, which over-reported the
                    // Zürich error and caused a false 1 mm rejection.
                    double ground = GroundDistanceMeters(source.Metadata.Crs, exact, approximate);
                    maxError = Math.Max(maxError, ground);
                }
            }

            return mesh;
        }

        private static double GroundDistanceMeters(
            TerrainSourceCrs crs,
            ProjectedCoordinate exact,
            ProjectedCoordinate approximate)
        {
            Wgs84Coordinate exactWgs84;
            Wgs84Coordinate approximateWgs84;

            if (crs == TerrainSourceCrs.Epsg3857)
            {
                exactWgs84 = WebMercator.Inverse(exact);
                approximateWgs84 = WebMercator.Inverse(approximate);
            }
            else if (crs == TerrainSourceCrs.Epsg4326)
            {
                exactWgs84 = new Wgs84Coordinate(exact.Y, exact.X);
                approximateWgs84 = new Wgs84Coordinate(approximate.Y, approximate.X);
            }
            else
            {
                throw new NotSupportedException("Unsupported terrain source CRS.");
            }

            return Wgs84Geodesic.Inverse(exactWgs84, approximateWgs84).DistanceMeters;
        }

        private static ProjectedCoordinate SourceAt(
            MapCoordinateContext c,
            TerrainRaster source,
            int col,
            int row,
            int width,
            int height)
        {
            return SourceAtFractional(c, source, col, row, width, height);
        }

        private static ProjectedCoordinate SourceAtFractional(
            MapCoordinateContext c,
            TerrainRaster source,
            double col,
            double row,
            int width,
            int height)
        {
            double x = -c.GeometryProfile.Cs2WidthMeters / 2d
                + col / (width - 1) * c.GeometryProfile.Cs2WidthMeters;
            double z = c.GeometryProfile.Cs2HeightMeters / 2d
                - row / (height - 1) * c.GeometryProfile.Cs2HeightMeters;
            Wgs84Coordinate w = c.CS2ToReal(new Cs2HorizontalCoordinate(x, z));

            if (source.Metadata.Crs == TerrainSourceCrs.Epsg3857)
                return WebMercator.Forward(w);
            if (source.Metadata.Crs == TerrainSourceCrs.Epsg4326)
                return new ProjectedCoordinate(w.LongitudeDegrees, w.LatitudeDegrees);
            throw new NotSupportedException("Unsupported terrain source CRS.");
        }

        private static int Repair(
            float[] v,
            int w,
            int h,
            int radius,
            CancellationToken token)
        {
            if (radius == 0)
                return 0;

            int repaired = 0;
            float[] original = (float[])v.Clone();
            for (int r = 0; r < h; r++)
            {
                token.ThrowIfCancellationRequested();
                for (int c = 0; c < w; c++)
                {
                    int idx = r * w + c;
                    if (!float.IsNaN(original[idx]))
                        continue;

                    bool found = false;
                    float best = 0f;
                    int bestD = int.MaxValue;
                    for (int dy = -radius; dy <= radius; dy++)
                    {
                        for (int dx = -radius; dx <= radius; dx++)
                        {
                            int rr = r + dy;
                            int cc = c + dx;
                            if (rr < 0 || rr >= h || cc < 0 || cc >= w)
                                continue;

                            float candidate = original[rr * w + cc];
                            if (float.IsNaN(candidate))
                                continue;

                            int distanceSquared = dx * dx + dy * dy;
                            if (distanceSquared < bestD)
                            {
                                bestD = distanceSquared;
                                best = candidate;
                                found = true;
                            }
                        }
                    }

                    if (found)
                    {
                        v[idx] = best;
                        repaired++;
                    }
                }
            }

            return repaired;
        }

        private static double Lerp(double a, double b, double t) => a + (b - a) * t;
    }
}
