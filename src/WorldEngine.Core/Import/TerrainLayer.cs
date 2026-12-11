using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Providers.Copernicus;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.National;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.USGS;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Plans the playable-area heightmap from the best elevation source for the place: USGS 3DEP
    /// where it covers the map, otherwise Copernicus GLO-30, then GLO-90 worldwide.
    /// Japan and the Netherlands use national lidar for playable heights by default, with Copernicus heights
    /// filling coverage gaps; gaps in the Dutch AHN are filled as <see cref="NationalTerrain.FillAhnGaps"/> describes.
    /// </summary>
    internal static class TerrainLayer
    {
        private const int Resolution = TerrainSampler.ProductionSize;
        private const int RepairRadius = 4;
        private const string Feature = "Elevation";

        public static async Task<TerrainPlan?> PlanAsync(ImportRequest request, MapCoordinateContext context, ISourceData source, IProgress<string>? progress, List<ReportEntry> report, CancellationToken token, WaterLayer? water = null)
        {
            var failures = new List<string>();
            var nationalCandidates = request.PreferNationalLidar == false
                ? Array.Empty<ProviderDescriptor>()
                : NationalTerrain.ForArea(context.AreaOfInterest, includePreviews: request.PreferNationalLidar == true).ToArray();
            var nationalFailures = new List<string>();
            string? nationalIssue = null;
            string? nationalSource = null;
            float[]? partial = null;
            bool blendAhnGaps = false;
            double nationalSpacing = 0;
            SampledElevation? elevation = null;

            foreach (ProviderDescriptor national in nationalCandidates)
            {
                string name = NationalTerrain.Name(national);
                try
                {
                    using var nationalStep = PlanTiming.Time("Terrain", name + " elevation");
                    var (raster, tileIssue) = await NationalTerrain.ReadAsync(national, context, source, progress, token).ConfigureAwait(false);
                    progress?.Report("Terrain: sampling " + name + " heights onto the map grid");
                    var (values, missing, _, _) = new TerrainSampler().ReadSamples(context, raster, Resolution, Resolution,
                        TerrainResamplingKernel.Bilinear, token);
                    if (missing == values.Length)
                    {
                        nationalFailures.Add(name + " has no elevation coverage on this map" +
                            (tileIssue == null ? "" : " (" + tileIssue + ")"));
                        continue;
                    }
                    nationalSource = name + " (" + raster.Metadata.VerticalReference + ", resampled by WorldEngine from "
                        + national.License.RequiredAttribution + ")";
                    nationalSpacing = raster.Metadata.NominalResolutionMeters;
                    if (missing == 0)
                        elevation = new SampledElevation(NationalGrid(context, values), nationalSource, nationalSpacing, isBareEarth: true);
                    else
                    {
                        partial = values;
                        blendAhnGaps = national == NationalTerrain.Ahn;
                        nationalIssue = name + " missing " + missing.ToString(CultureInfo.InvariantCulture) + " of "
                            + values.Length.ToString(CultureInfo.InvariantCulture) + " playable height samples";
                    }
                    if (nationalIssue != null && tileIssue != null) nationalIssue += " (" + tileIssue + ")";
                    break;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { nationalFailures.Add(name + ": " + ex.Message); }
            }

            if (elevation == null)
            {
                if (nationalIssue == null && nationalFailures.Count > 0)
                    nationalIssue = string.Join(". ", nationalFailures.Select(issue => issue.TrimEnd('.')));
                var attempts = new List<KeyValuePair<string, Func<Task<SampledElevation>>>>();
                if (nationalCandidates.Length == 0 && new Usgs3DepTerrainProvider().Descriptor.Coverage.Covers(context.AreaOfInterest))
                    attempts.Add(Attempt("USGS 3DEP", () => FromUsgs(context, source, progress, token)));
                attempts.Add(Attempt("Copernicus GLO-30", () => FromCopernicus(CopernicusDemVariant.Glo30, context, source, progress, token)));
                attempts.Add(Attempt("Copernicus GLO-90", () => FromCopernicus(CopernicusDemVariant.Glo90, context, source, progress, token)));

                foreach (KeyValuePair<string, Func<Task<SampledElevation>>> attempt in attempts)
                {
                    try
                    {
                        using (PlanTiming.Time("Terrain", attempt.Key + " elevation"))
                            elevation = await attempt.Value().ConfigureAwait(false);
                        break;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        failures.Add(ex is SourceUnavailableException ? ex.Message : attempt.Key + ": " + ex.Message);
                    }
                }
            }

            if (elevation == null)
            {
                if (nationalIssue != null) failures.Insert(0, nationalIssue);
                report.Add(new ReportEntry(Outcome.Skipped, Feature,
                    "no elevation source could be used, so the terrain was left unchanged. " + string.Join(" ", failures)));
                return null;
            }

            if (nationalIssue != null)
                nationalIssue = nationalIssue.TrimEnd('.') + ". Used " + elevation.Source + " fallback";
            if (partial != null)
            {
                if (blendAhnGaps)
                {
                    AhnGapFill filled;
                    using (PlanTiming.Time("Terrain", "AHN gap fill"))
                        filled = NationalTerrain.FillAhnGaps(partial, elevation.Grid, context.HorizontalScale,
                            water?.WaterSamples(Resolution, elevation.Grid.GridSpacingMeters), token);
                    nationalIssue += " (" + filled.Describe() + ")";
                }
                else
                {
                    FillNationalGaps(partial, elevation.Grid, token);
                    nationalIssue += " (EGM2008 gap heights alongside the native national vertical datum)";
                }
                elevation = new SampledElevation(NationalGrid(context, partial), nationalSource + " + " + elevation.Source, nationalSpacing);
            }

            TerrainGrid playable = elevation.Grid;
            // Kept for the cuttings of motorways that smoothing fills in (Cuttings, Roads Layer).
            TerrainGrid unsmoothed = playable;
            var step = PlanTiming.Time("Terrain", "smoothing and sea floor");
            double sourceSpacing = elevation.SourceSpacingMetres * context.HorizontalScale;
            // The global surface model can turn roofs and tree crowns into bumps on roads.
            bool gentleLight = request.Smoothing == Smoothing.Light
                && (elevation.IsBareEarth || TerrainSmoothing.HasBroadFlatGround(playable));
            if (request.Smoothing != Smoothing.Off)
            {
                progress?.Report("Terrain: smoothing heights");
                playable = request.Smoothing == Smoothing.Light && !gentleLight
                    ? TerrainSmoothing.LightForDrainageBanks(playable, sourceSpacing)
                    : TerrainSmoothing.Apply(playable, request.Smoothing, sourceSpacing);
            }
            // The ocean decides the coast when the water data could be downloaded; the sea floor
            // is carved after smoothing so the shelf keeps its depth.
            bool coastal = CoastDecision.IsCoastal(playable, water?.HasSea);
            if ((request.Smoothing == Smoothing.Strong || gentleLight) && request.Includes(Layer.Water) && water?.HasSea == true)
            {
                var light = TerrainSmoothing.LightForDrainageBanks(unsmoothed, sourceSpacing);
                playable = water.KeepDrainageBanks(playable, light, includeSea: gentleLight);
            }
            if (water != null) playable = water.ShapeTerrain(playable, progress);
            step.Dispose();
            var surroundingsReport = new List<ReportEntry>();
            TerrainGrid? world;
            using (PlanTiming.Time("Terrain", "surroundings"))
                world = await SurroundingsLayer.PlanAsync(request, playable, coastal, source, progress, surroundingsReport, token).ConfigureAwait(false);

            using var fitStep = PlanTiming.Time("Terrain", "height fit");
            progress?.Report("Terrain: fitting heights to the game's height range");
            HeightFit fit = TerrainFit.Choose(playable, world, coastal, request.SeaLevelMetres);
            water?.UseFit(fit);
            string reason = elevation.Source;
            if (fit.IsSquashed)
                reason += "; heights squashed by factor " + fit.Factor.ToString("0.###", CultureInfo.InvariantCulture)
                    + " to fit the game's " + GameHeightRange.MaximumScaleMetres.ToString("0", CultureInfo.InvariantCulture) + " m height range";
            if (nationalIssue != null) reason += ". " + nationalIssue;
            report.Add(new ReportEntry(fit.IsSquashed || nationalIssue != null ? Outcome.Approximated : Outcome.Built, Feature, reason));
            report.AddRange(surroundingsReport);
            SurroundingsPlan? surroundings = world == null ? null : new SurroundingsPlan(world.Width, world.GridSpacingMeters * (world.Width - 1),
                fit.EncodeR16(world), fit.HeightScaleMetres, fit.HeightOffsetMetres, SurroundingsLayer.SourceName);
            var plan = new TerrainPlan(Resolution, playable.GridSpacingMeters, fit.EncodeR16(playable),
                fit.HeightScaleMetres, fit.HeightOffsetMetres, elevation.Source, surroundings);
            if (request.Smoothing != Smoothing.Off && request.Includes(Layer.Roads)) plan.KeepUnsmoothed(fit.EncodeR16(unsmoothed));
            return plan;
        }

        private static void FillNationalGaps(float[] national, TerrainGrid fallback, CancellationToken token)
        {
            for (int row = 0; row < Resolution; row++)
            {
                token.ThrowIfCancellationRequested();
                for (int col = 0; col < Resolution; col++)
                {
                    int i = row * Resolution + col;
                    if (float.IsNaN(national[i])) national[i] = fallback[row, col];
                }
            }
        }

        private static TerrainGrid NationalGrid(MapCoordinateContext context, float[] values) =>
            new TerrainGrid(Resolution, Resolution, context.GeometryProfile.Cs2WidthMeters / (Resolution - 1), values);

        private static async Task<SampledElevation> FromUsgs(MapCoordinateContext context, ISourceData source, IProgress<string>? progress, CancellationToken token)
        {
            const string name = "USGS 3DEP";
            Usgs3DepTerrainProvider usgs = new Usgs3DepTerrainProvider();
            Usgs3DepTerrainRequestPlan plan = usgs.PlanHighFidelity(context);

            progress?.Report("Terrain: asking " + name + " which elevation data covers the map");
            Usgs3DepCatalogMetadata catalog;
            using (Stream s = (await Fetch(name, plan.CatalogRequest, source, token).ConfigureAwait(false)).OpenRead())
                catalog = Usgs3DepTerrainProvider.ParseCatalog(s);
            // Issue #7: the policy box reaches past the data (Hokkaido lies in it); no dataset under the map means no 3DEP heights.
            if (catalog.DatasetIds.Count == 0 && catalog.Sources.Count == 0 && catalog.VerticalDatums.Count == 0)
                throw new SourceUnavailableException(name + ": no 3DEP elevation data under the map.");

            var metadata = new TerrainSourceMetadata("usgs", "3dep-dynamic", Usgs3DepTerrainProvider.DatasetVersion, TerrainSourceCrs.Epsg3857,
                catalog.VerticalReferenceLabel, "metres", Math.Max(0.001, plan.NominalGroundPixelSpacingMeters), "USGS tiled exportImage");
            var mosaic = new UsgsTerrainRasterMosaicBuilder(plan, metadata);
            // All tiles are asked for at once: the provider's rate limit lets two run at a time, where
            // one after the other left the second connection idle (16 tiles took 2 min 44 s for San
            // Francisco). The first failure fails the source; the tiles are decoded in plan order.
            int done = 0;
            using (var failed = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                Task<SourceResponse>[] downloads = plan.ElevationTiles.Select(async tile =>
                {
                    SourceResponse r;
                    try { r = await Fetch(name, tile.Request, source, failed.Token).ConfigureAwait(false); }
                    catch (Exception) { failed.Cancel(); throw; }
                    progress?.Report("Terrain: downloading " + name + " elevation (" + Interlocked.Increment(ref done) + " of " + plan.ElevationTiles.Count + ")");
                    return r;
                }).ToArray();
                try { await Task.WhenAll(downloads).ConfigureAwait(false); }
                catch (Exception)
                {
                    token.ThrowIfCancellationRequested();
                    // The first real failure, not the cancels it caused in the other tiles.
                    Exception first = downloads.Where(d => d.IsFaulted).Select(d => d.Exception!.InnerException!).FirstOrDefault()
                        ?? new SourceUnavailableException(name + ": elevation download failed.");
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
                }
                // Ticket #89: the tiles (8-17 MB each) are decoded side by side, and added in plan order.
                TerrainRaster[] decodedTiles;
                using (PlanTiming.Time("Terrain", name + " decoding " + plan.ElevationTiles.Count.ToString(CultureInfo.InvariantCulture) + " tiles"))
                    decodedTiles = await Task.WhenAll(plan.ElevationTiles.Select((tile, i) => Task.Run(() =>
                    {
                        using (Stream s = downloads[i].Result.OpenRead())
                            return new GeoTiffFloat32Decoder().Decode(s, metadata, tile.West, tile.South, tile.East, tile.North);
                    }, token))).ConfigureAwait(false);
                for (int i = 0; i < plan.ElevationTiles.Count; i++) mosaic.Add(plan.ElevationTiles[i], decodedTiles[i]);
            }

            progress?.Report("Terrain: sampling " + name + " heights onto the map grid");
            using var step = PlanTiming.Time("Terrain", name + " sampling");
            TerrainRaster raster = mosaic.Build();
            TerrainSamplingResult sampled = new TerrainSampler().Sample(context, raster, Resolution, Resolution, RepairRadius, TerrainResamplingKernel.BoundedCatmullRom, token);
            return new SampledElevation(sampled.Grid, name + " (" + catalog.VerticalReferenceLabel + ")", plan.NominalGroundPixelSpacingMeters, isBareEarth: true);
        }

        private static async Task<SampledElevation> FromCopernicus(CopernicusDemVariant variant, MapCoordinateContext context, ISourceData source, IProgress<string>? progress, CancellationToken token)
        {
            string name = variant == CopernicusDemVariant.Glo30 ? "Copernicus GLO-30" : "Copernicus GLO-90";
            var provider = new CopernicusDemTerrainProvider(variant);
            CopernicusDemRequestPlan plan = provider.Plan(context);
            VerticalNormalizationResult vertical = VerticalReferenceNormalizer.NormalizeSingleSourceOrthometric(CopernicusDemTerrainProvider.VerticalReference);
            var metadata = new TerrainSourceMetadata(provider.Descriptor.ProviderId.Value, provider.Descriptor.DatasetId.Value, provider.Descriptor.DatasetVersion,
                TerrainSourceCrs.Epsg4326, vertical.Source.SourceLabel, "metres", plan.NativeResolutionMeters, "Copernicus COG");
            // Downloaded one after the other as before; ticket #89: each tile is decoded while the next downloads.
            var decoding = new List<Task<TerrainRaster>>();
            for (int i = 0; i < plan.Tiles.Count; i++)
            {
                CopernicusDemTilePlan tile = plan.Tiles[i];
                progress?.Report("Terrain: downloading " + name + " elevation (" + (i + 1) + " of " + plan.Tiles.Count + ")");
                SourceResponse response = await Fetch(name, tile.Request, source, token).ConfigureAwait(false);
                decoding.Add(Task.Run(() =>
                {
                    using (Stream s = response.OpenRead())
                        return new GeoTiffFloat32Decoder().Decode(s, metadata, tile.WestLongitudeDegrees, tile.SouthLatitudeDegrees, tile.EastLongitudeDegrees, tile.NorthLatitudeDegrees);
                }, token));
            }
            List<TerrainRaster> decoded = (await Task.WhenAll(decoding).ConfigureAwait(false)).ToList();

            progress?.Report("Terrain: sampling " + name + " heights onto the map grid");
            using var step = PlanTiming.Time("Terrain", name + " sampling");
            TerrainRaster raster = CopernicusTerrainRasterMosaic.Build(plan, decoded, context.AreaOfInterest, metadata, token);
            TerrainSamplingResult sampled = new TerrainSampler().Sample(context, raster, Resolution, Resolution, RepairRadius, token);
            return new SampledElevation(sampled.Grid, name, plan.NativeResolutionMeters);
        }

        private static async Task<SourceResponse> Fetch(string sourceName, DownloadRequestSpec request, ISourceData source, CancellationToken token)
        {
            SourceResponse response = await source.FetchAsync(request, token).ConfigureAwait(false);
            if (!response.Succeeded)
                throw new SourceUnavailableException(sourceName + ": elevation download failed (" + response.Failure + ").");
            return response;
        }

        private static KeyValuePair<string, Func<Task<SampledElevation>>> Attempt(string name, Func<Task<SampledElevation>> plan) =>
            new KeyValuePair<string, Func<Task<SampledElevation>>>(name, plan);

        private sealed class SourceUnavailableException : Exception
        {
            public SourceUnavailableException(string message) : base(message) { }
        }

        private sealed class SampledElevation
        {
            public SampledElevation(TerrainGrid grid, string source, double sourceSpacingMetres, bool isBareEarth = false)
            {
                Grid = grid;
                Source = source;
                SourceSpacingMetres = sourceSpacingMetres;
                IsBareEarth = isBareEarth;
            }
            public TerrainGrid Grid { get; }
            public string Source { get; }
            public bool IsBareEarth { get; }
            /// <summary>Size of one source pixel in real metres.</summary>
            public double SourceSpacingMetres { get; }
        }
    }
}
