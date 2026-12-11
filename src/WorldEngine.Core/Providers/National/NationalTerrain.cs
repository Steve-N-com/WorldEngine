using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.RateLimiting;
using WorldEngine.Core.Providers.USGS;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Providers.National
{
    /// <summary>National bare-earth rasters, sampled onto the same grid as other elevation sources.</summary>
    internal static partial class NationalTerrain
    {
        internal static readonly ProviderDescriptor Gsi = new ProviderDescriptor(
            new ProviderId("gsi-dem5a"), new DatasetId("dem5a"), "xyz-png",
            new[] { ProviderLayerKind.Elevation }, ProviderCoverage.Regional(23.8, 46, new LongitudeInterval(122.7, 154)),
            5, ProviderAuthorityTier.NationalAuthoritative, 0, CredentialRequirement.None,
            new RateLimitPolicy(4, TimeSpan.FromMilliseconds(100), 1, TimeSpan.FromSeconds(15), 1024 * 1024),
            new LicenseDescriptor("gsi-content-terms-pdl-1.0", LicenseClass.AttributionRequired,
                "https://www.gsi.go.jp/kikakuchousei/kikakuchousei40182.html",
                "Geospatial Information Authority of Japan (国土地理院), https://maps.gsi.go.jp/development/ichiran.html"));

        internal static readonly ProviderDescriptor Ahn = new ProviderDescriptor(
            new ProviderId("pdok-ahn"), new DatasetId("dtm_05m"), "wcs-v1.0",
            new[] { ProviderLayerKind.Elevation }, ProviderCoverage.Regional(50.7, 53.75, new LongitudeInterval(3.15, 7.35)),
            0.5, ProviderAuthorityTier.NationalAuthoritative, 0, CredentialRequirement.None,
            new RateLimitPolicy(2, TimeSpan.FromMilliseconds(250), 1, TimeSpan.FromSeconds(45), 96 * 1024 * 1024),
            new LicenseDescriptor("CC0-1.0", LicenseClass.PublicDomain,
                "https://data.overheid.nl/en/dataset/47567-actueel-hoogtebestand-nederland--ahn--dtm", "AHN / Rijkswaterstaat via PDOK"));

        internal static IEnumerable<ProviderDescriptor> ForArea(AreaOfInterest area, bool includePreviews)
        {
            GeographicEnvelope envelope = area.ProviderQueryEnvelope;
            IEnumerable<ProviderDescriptor> candidates = new[] { Gsi, Ahn };
            if (includePreviews) candidates = candidates.Concat(RegionalSources);
            return candidates.Where(provider =>
            {
                // These bounds only decide whether to ask. The actual response determines coverage.
                ProviderCoverage region = provider.Coverage;
                return envelope.SouthDegrees <= region.MaxLatitude && envelope.NorthDegrees >= region.MinLatitude
                    && region.LongitudeIntervals.Any(lon => envelope.LongitudeIntervals.Any(
                        i => i.WestDegrees <= lon.EastDegrees && i.EastDegrees >= lon.WestDegrees));
            });
        }

        internal static string Name(ProviderDescriptor provider)
        {
            if (provider == Gsi) return "GSI DEM5A";
            if (provider == Ahn) return "PDOK AHN DTM";
            return RegionalName(provider);
        }

        internal static Task<(TerrainRaster Raster, string? TileIssue)> ReadAsync(ProviderDescriptor provider,
            MapCoordinateContext context, ISourceData source, IProgress<string>? progress, CancellationToken token)
        {
            progress?.Report("Terrain: downloading " + Name(provider) + " bare-earth elevation");
            if (provider == Gsi) return ReadGsiAsync(context, source, token);
            if (provider == Ahn) return ReadAhnAsync(context, source, token);
            return ReadRegionalAsync(provider, context, source, token);
        }

        private static async Task<(TerrainRaster Raster, string? TileIssue)> ReadGsiAsync(MapCoordinateContext context,
            ISourceData source, CancellationToken token)
        {
            var (west, south, east, north) = Bounds(context);
            double halfWorld = Math.PI * WebMercator.EarthRadiusMeters;
            int zoom = 15;
            double tileSpan = 2 * halfWorld / (1 << zoom);
            // Keep wide imports bounded. At those scales the game grid also samples more coarsely.
            while (Math.Max(east - west, north - south) > 18 * tileSpan && zoom > 1)
            {
                zoom--;
                tileSpan *= 2;
            }
            // Include one source pixel around the playable bounds for bilinear sampling at its edge.
            double pixel = tileSpan / GsiElevationPng.Size;
            int left = (int)Math.Floor((west - pixel + halfWorld) / tileSpan);
            int right = (int)Math.Floor((east + pixel + halfWorld) / tileSpan);
            int top = (int)Math.Floor((halfWorld - north - pixel) / tileSpan);
            int bottom = (int)Math.Floor((halfWorld - south + pixel) / tileSpan);
            int columns = right - left + 1, rows = bottom - top + 1;
            int width = columns * GsiElevationPng.Size, height = rows * GsiElevationPng.Size;
            var mosaic = new float[checked(width * height)];
            for (int i = 0; i < mosaic.Length; i++) mosaic[i] = float.NaN;
            int missing = 0, failed = 0;
            string? firstFailure = null;
            int count = rows * columns;

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromMinutes(2));
            for (int start = 0; start < count && !budget.IsCancellationRequested; start += Gsi.RateLimitPolicy.MaximumConcurrentRequests)
            {
                var batch = Enumerable.Range(start, Math.Min(Gsi.RateLimitPolicy.MaximumConcurrentRequests, count - start))
                    .Select(ReadTileAsync).ToArray();
                var tiles = await Task.WhenAll(batch).ConfigureAwait(false);
                foreach (var tile in tiles)
                {
                    if (tile.Values != null)
                    {
                        int destination = tile.Index / columns * GsiElevationPng.Size * width + tile.Index % columns * GsiElevationPng.Size;
                        for (int row = 0; row < GsiElevationPng.Size; row++)
                            Array.Copy(tile.Values, row * GsiElevationPng.Size, mosaic, destination + row * width, GsiElevationPng.Size);
                    }
                    else if (tile.Failure != null)
                    {
                        failed++;
                        firstFailure ??= tile.Failure;
                    }
                    else missing++;
                }
            }
            token.ThrowIfCancellationRequested();
            string? issue = missing > 0 ? Invariant($"{missing} GSI tile{(missing == 1 ? "" : "s")} outside DEM5A coverage") : null;
            if (failed > 0)
                issue = Join(issue, Invariant($"{failed} GSI tile downloads or decodes failed ({firstFailure})"));
            if (budget.IsCancellationRequested)
                issue = Join(issue, "GSI download budget elapsed");
            double spacing = Math.Max(5, pixel * LatitudeFactor(context));
            var metadata = Metadata(Gsi, "T.P. or local island datum", spacing, "GSI Web Mercator XYZ");
            return (TerrainRaster.AdoptOwnedBuffer(width, height, left * tileSpan - halfWorld, halfWorld - (bottom + 1) * tileSpan,
                (right + 1) * tileSpan - halfWorld, halfWorld - top * tileSpan, mosaic, metadata), issue);

            async Task<(int Index, float[]? Values, string? Failure)> ReadTileAsync(int index)
            {
                string tile = Invariant($"{zoom}/{left + index % columns}/{top + index / columns}");
                var request = Request(Gsi, tile, "https://cyberjapandata.gsi.go.jp/xyz/dem5a_png/" + tile + ".png");
                request.Budget = new DownloadBudget(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(8),
                    TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15));
                try
                {
                    SourceResponse response = await source.FetchAsync(request, budget.Token).ConfigureAwait(false);
                    if (!response.Succeeded)
                        return (index, null, response.StatusCode == HttpStatusCode.NotFound ? null : response.Failure);
                    using Stream png = response.OpenRead();
                    return (index, GsiElevationPng.Read(png), null);
                }
                catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    return (index, null, "download budget elapsed");
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is ArgumentException || ex is HttpRequestException)
                {
                    return (index, null, ex.Message);
                }
            }
        }

        private static async Task<(TerrainRaster Raster, string? TileIssue)> ReadAhnAsync(MapCoordinateContext context,
            ISourceData source, CancellationToken token)
        {
            var (west, south, east, north) = Bounds(context);
            // The service scales the native grid before reprojecting. Ask for game-grid detail
            // with a small margin; the GeoTIFF tiepoint records the actual returned grid.
            // PDOK rejects a request above 4000 pixels per axis.
            const int maxSize = 4000;
            double spacing = Math.Max(0.5, context.RealWorldWidthMeters / (maxSize - 6));
            double projectedPixel = spacing / LatitudeFactor(context);
            var sw = WebMercator.Inverse(new ProjectedCoordinate(west - 3 * projectedPixel, south - 3 * projectedPixel));
            var ne = WebMercator.Inverse(new ProjectedCoordinate(east + 3 * projectedPixel, north + 3 * projectedPixel));
            int width = Math.Min(maxSize, (int)Math.Ceiling((east - west) / projectedPixel) + 6);
            int height = Math.Min(maxSize, (int)Math.Ceiling((north - south) / projectedPixel) + 6);
            string query = Invariant($"subset=x({sw.LongitudeDegrees:F7},{ne.LongitudeDegrees:F7})&subset=y({sw.LatitudeDegrees:F7},{ne.LatitudeDegrees:F7})&scaleSize=x({width}),y({height})");
            const string service = "https://service.pdok.nl/rws/ahn/wcs/v1_0?service=WCS&version=2.0.1&request=GetCoverage&coverageId=dtm_05m";
            const string crs = "&subsettingCrs=http://www.opengis.net/def/crs/EPSG/0/4326&outputCrs=http://www.opengis.net/def/crs/EPSG/0/3857";
            var request = Request(Ahn, "3857/" + query, service + crs + "&format=image/tiff&" + query);
            var response = await source.FetchAsync(request, token).ConfigureAwait(false);
            if (!response.Succeeded) throw new IOException("elevation download failed (" + response.Failure.TrimEnd('.') + ")");

            using Stream stream = response.OpenRead();
            var metadata = Metadata(Ahn, "NAP", spacing, "PDOK WCS GeoTIFF");
            TerrainRaster raster = new GeoTiffFloat32Decoder().Decode(stream, metadata, double.NaN, double.NaN, double.NaN, double.NaN, maxSize + 2);
            return (raster, null);
        }

        private static TerrainSourceMetadata Metadata(ProviderDescriptor provider, string vertical, double spacing, string referencing) =>
            new TerrainSourceMetadata(provider.ProviderId.Value, provider.DatasetId.Value, provider.DatasetVersion,
                TerrainSourceCrs.Epsg3857, vertical, "metres", spacing, referencing);

        private static (double West, double South, double East, double North) Bounds(MapCoordinateContext context)
        {
            var boundary = context.MapBoundaryWgs84.Select(WebMercator.Forward).ToArray();
            return (boundary.Min(p => p.X), boundary.Min(p => p.Y), boundary.Max(p => p.X), boundary.Max(p => p.Y));
        }

        private static double LatitudeFactor(MapCoordinateContext context) =>
            Math.Cos(context.CenterWgs84.LatitudeDegrees * Math.PI / 180);

        private static DownloadRequestSpec Request(ProviderDescriptor provider, string tile, string url) =>
            new DownloadRequestSpec(new ProviderRequestIdentity(provider, "GET", tile), _ => new HttpRequestMessage(HttpMethod.Get, url));

        private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

        private static string Join(string? first, string next) => first == null ? next : first + ", " + next;
    }
}
