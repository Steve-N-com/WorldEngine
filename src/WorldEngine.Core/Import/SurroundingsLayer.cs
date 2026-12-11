using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Providers.Bathymetry;
using WorldEngine.Core.Providers.Copernicus;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.USGS;
using WorldEngine.Core.Terrain;
using WorldEngine.Core.Water;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Plans the terrain around the playable area (the game's world heightmap) from Copernicus
    /// GLO-90, a coarse worldwide source. Near the playable border it blends into the playable
    /// heights so there is no step; sea lies below sea level so the playable coast is not walled in.
    /// Sea handling follows Real World Maps: Overlay &amp; Builder (cs2-map-overlay, MIT).
    /// </summary>
    internal static class SurroundingsLayer
    {
        private const string Feature = SurroundingsPlan.ReportFeature;
        public const string SourceName ="Copernicus GLO-90";
        private const int RepairRadius = 4;
        private const string SeaFloorFeature = SurroundingsPlan.SeaFloorReportFeature;

        /// <summary>Copernicus has no height over open sea, also inside a tile it publishes: such samples are sea level.</summary>
        private const float SeaLevelMetres = 0f;

        // Copernicus has heights at about 0 m over the sea and no tile at all where there is only
        // sea. Without water data outside the playable area, ground this low is taken to be sea.
        private const float SeaBelowMetres = 0.5f;
        private const float SeaFloorMetres = -4f;

        // Width of the band outside the playable border over which the surroundings blend from the
        // playable edge into their own heights, as a fraction of the playable width.
        private const double BlendFraction = 1d / 16d;

        /// <summary>
        /// Returns the surroundings heights at the playable grid's resolution, or null with a
        /// report entry saying why. Never throws except on cancellation.
        /// </summary>
        public static async Task<TerrainGrid?> PlanAsync(ImportRequest request, TerrainGrid playable, bool coastal, ISourceData source, IProgress<string>? progress, List<ReportEntry> report, CancellationToken token)
        {
            if (request.SurroundingsSizeMetres == 0d) return null;
            if (request.SurroundingsSizeMetres <= request.MapSizeMetres)
            {
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "the map has no area around the playable square"));
                return null;
            }
            try
            {
                MapCoordinateContext context = MapCoordinateContext.CreateSquare(request.Centre,
                    request.SurroundingsSizeMetres / request.Scale, 0d, request.Scale);
                TerrainGrid world = await SampleAsync(context, playable.Width, source, progress, token).ConfigureAwait(false);
                var seaFloor = request.PreviewBathymetry
                    ? await TrySeaFloorAsync(context, world.Width, coastal, source, progress, report, token).ConfigureAwait(false)
                    : null;
                progress?.Report("Terrain: joining the surroundings to the playable area");
                TerrainGrid joined = Join(world, playable, seaFloor, (float)-request.SeaLevelMetres, token);
                report.Add(new ReportEntry(Outcome.Built, Feature, SourceName));
                if (seaFloor != null) report.Add(SeaFloorReport(seaFloor));
                return joined;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                string reason = ex is SourceUnavailableException ? ex.Message : SourceName + ": " + ex.Message;
                report.Add(new ReportEntry(Outcome.Skipped, Feature, "the terrain around the playable area was left unchanged. " + reason));
                return null;
            }
        }

        private static async Task<TerrainGrid> SampleAsync(MapCoordinateContext context, int resolution, ISourceData source, IProgress<string>? progress, CancellationToken token)
        {
            var provider = new CopernicusDemTerrainProvider(CopernicusDemVariant.Glo90);
            CopernicusDemRequestPlan plan = provider.Plan(context);
            VerticalNormalizationResult vertical = VerticalReferenceNormalizer.NormalizeSingleSourceOrthometric(CopernicusDemTerrainProvider.VerticalReference);
            var metadata = new TerrainSourceMetadata(provider.Descriptor.ProviderId.Value, provider.Descriptor.DatasetId.Value, provider.Descriptor.DatasetVersion,
                TerrainSourceCrs.Epsg4326, vertical.Source.SourceLabel, "metres", plan.NativeResolutionMeters, "Copernicus COG");
            var decoder = new GeoTiffFloat32Decoder();
            var decoded = new List<TerrainRaster>();
            for (int i = 0; i < plan.Tiles.Count; i++)
            {
                CopernicusDemTilePlan tile = plan.Tiles[i];
                progress?.Report("Terrain: downloading " + SourceName + " elevation for the surroundings (" + (i + 1) + " of " + plan.Tiles.Count + ")");
                SourceResponse response = await source.FetchAsync(tile.Request, token).ConfigureAwait(false);
                if (!response.Succeeded)
                {
                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        decoded.Add(SeaTile(tile, metadata));
                        continue;
                    }
                    throw new SourceUnavailableException(SourceName + ": elevation download failed (" + response.Failure + ").");
                }
                using (Stream s = response.OpenRead())
                    decoded.Add(decoder.Decode(s, metadata, tile.WestLongitudeDegrees, tile.SouthLatitudeDegrees, tile.EastLongitudeDegrees, tile.NorthLatitudeDegrees));
            }

            progress?.Report("Terrain: sampling " + SourceName + " heights for the surroundings");
            TerrainRaster raster = CopernicusTerrainRasterMosaic.Build(plan, decoded, context.AreaOfInterest, metadata, token);
            // The source has a height every 90 m: a mesh within 10 cm is far finer than the data (the 1 mm of
            // the playable terrain fails on a 115 km square, Surrey BC at 50%).
            return new TerrainSampler { MeshToleranceMetres = 0.1d }.Sample(context, raster, resolution, resolution, RepairRadius, TerrainResamplingKernel.Bilinear, SeaLevelMetres, token).Grid;
        }

        /// <summary>Copernicus publishes no tile where there is only sea: such a tile is sea level.</summary>
        private static TerrainRaster SeaTile(CopernicusDemTilePlan tile, TerrainSourceMetadata metadata)
        {
            return new TerrainRaster(2, 2, tile.WestLongitudeDegrees, tile.SouthLatitudeDegrees, tile.EastLongitudeDegrees, tile.NorthLatitudeDegrees,
                new float[4], metadata);
        }

        /// <summary>
        /// Lowers the sea, takes the playable heights inside the playable square, and blends from the
        /// playable edge into the surroundings over a band outside it.
        /// </summary>
        private static TerrainGrid Join(TerrainGrid world, TerrainGrid playable, SeaFloor? seaFloor, float bottom, CancellationToken token)
        {
            int n = world.Width;
            double worldHalf = world.GridSpacingMeters * (n - 1) / 2d;
            double half = playable.GridSpacingMeters * (playable.Width - 1) / 2d;
            double band = 2d * half * BlendFraction;
            float[] values = world.CloneValues();
            Parallel.For(0, n, new ParallelOptions { CancellationToken = token }, row =>
            {
                double z = worldHalf - row * world.GridSpacingMeters;
                int measured = 0, shelf = 0, clipped = 0;
                for (int column = 0; column < n; column++)
                {
                    double x = -worldHalf + column * world.GridSpacingMeters;
                    int i = row * n + column;
                    float own = values[i];
                    if (own < SeaBelowMetres) own = Math.Min(own, SeaFloorMetres);
                    double outside = Math.Max(Math.Abs(x), Math.Abs(z)) - half;
                    float edge = PlayableAt(playable, half, Math.Max(-half, Math.Min(half, x)), Math.Max(-half, Math.Min(half, z)));
                    if (outside <= 0d) { values[i] = edge; continue; }
                    if (seaFloor != null && own <= SeaFloorMetres && seaFloor.IsOcean(row, column))
                    {
                        float depth = seaFloor.Depth[row, column];
                        float usable = Math.Max(depth, bottom);
                        if (usable < own)
                        {
                            measured++;
                            if (depth < bottom) clipped++;
                            own = usable;
                        }
                        else shelf++;
                    }
                    double t = Math.Min(1d, outside / band);
                    double weight = t * t * (3d - 2d * t);
                    values[i] = (float)(edge + (own - edge) * weight);
                }
                if (seaFloor != null)
                {
                    Interlocked.Add(ref seaFloor.Measured, measured);
                    Interlocked.Add(ref seaFloor.Shelf, shelf);
                    Interlocked.Add(ref seaFloor.Clipped, clipped);
                }
            });
            return new TerrainGrid(n, n, world.GridSpacingMeters, values);
        }

        private static async Task<SeaFloor?> TrySeaFloorAsync(MapCoordinateContext context, int resolution, bool coastal,
            ISourceData source, IProgress<string>? progress, List<ReportEntry> report, CancellationToken token)
        {
            ProviderDescriptor? provider = RegionalBathymetry.For(context);
            if (provider == null || !coastal)
            {
                report.Add(KeepShelf(provider == null ? "the surroundings are outside the regional bathymetry coverage" : "the playable area is inland"));
                return null;
            }

            string name = RegionalBathymetry.Name(provider);
            using var time = CancellationTokenSource.CreateLinkedTokenSource(token);
            time.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                progress?.Report("Terrain: downloading " + name + " bathymetry for the surroundings");
                TerrainGrid depth = await RegionalBathymetry.SampleAsync(provider, context, resolution, source, time.Token).ConfigureAwait(false);
                int maskResolution = Math.Min(2048, resolution);
                WaterMap water = await WaterLayer.ReadMapAsync(context, source, maskResolution, time.Token,
                    context.GeometryProfile.Cs2WidthMeters).ConfigureAwait(false);
                return new SeaFloor(provider, depth, water);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                report.Add(KeepShelf(name + " or the surroundings ocean mask took too long"));
                return null;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                report.Add(KeepShelf(name + " or the surroundings ocean mask could not be used (" + ex.Message + ")"));
                return null;
            }
        }

        private static ReportEntry KeepShelf(string reason) =>
            new ReportEntry(Outcome.Skipped, SeaFloorFeature, "kept the -4 m shelf because " + reason);

        private static ReportEntry SeaFloorReport(SeaFloor sea)
        {
            string source = RegionalBathymetry.Name(sea.Provider);
            if (sea.Measured == 0) return KeepShelf(source + " had no usable depths below the shelf in mapped ocean");
            string reason = sea.Measured.ToString("N0", CultureInfo.InvariantCulture) + " ocean samples shaped from "
                + sea.Provider.License.RequiredAttribution + " (" + RegionalBathymetry.Datum(sea.Provider) + "); "
                + sea.Shelf.ToString("N0", CultureInfo.InvariantCulture) + " retained the shelf where depths were shallower or unavailable";
            if (sea.Clipped > 0)
                reason += "; " + sea.Clipped.ToString("N0", CultureInfo.InvariantCulture) + " limited by the game's minimum height";
            return new ReportEntry(Outcome.Approximated, SeaFloorFeature, reason);
        }

        private sealed class SeaFloor
        {
            public SeaFloor(ProviderDescriptor provider, TerrainGrid depth, WaterMap water)
            {
                Provider = provider; Depth = depth; Water = water;
            }

            public ProviderDescriptor Provider { get; }
            public TerrainGrid Depth { get; }
            private WaterMap Water { get; }
            public int Measured, Shelf, Clipped;

            public bool IsOcean(int row, int column)
            {
                int last = Water.Resolution - 1;
                int r = Math.Min(last, row * Water.Resolution / (Depth.Height - 1));
                int c = Math.Min(last, column * Water.Resolution / (Depth.Width - 1));
                return Water.Classes[r * Water.Resolution + c] == WaterClass.Ocean;
            }
        }

        private static float PlayableAt(TerrainGrid playable, double half, double x, double z)
        {
            double column = (x + half) / playable.GridSpacingMeters;
            double row = (half - z) / playable.GridSpacingMeters;
            int last = playable.Width - 1;
            int c0 = Math.Min(last - 1, (int)Math.Floor(column)), r0 = Math.Min(last - 1, (int)Math.Floor(row));
            double tc = Math.Max(0d, Math.Min(1d, column - c0)), tr = Math.Max(0d, Math.Min(1d, row - r0));
            double top = playable[r0, c0] + (playable[r0, c0 + 1] - playable[r0, c0]) * tc;
            double bottom = playable[r0 + 1, c0] + (playable[r0 + 1, c0 + 1] - playable[r0 + 1, c0]) * tc;
            return (float)(top + (bottom - top) * tr);
        }

        private sealed class SourceUnavailableException : Exception
        {
            public SourceUnavailableException(string message) : base(message) { }
        }
    }
}
