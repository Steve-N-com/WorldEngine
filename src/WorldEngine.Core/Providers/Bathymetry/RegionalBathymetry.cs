using System;
using System.Collections.Generic;
using System.IO;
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

namespace WorldEngine.Core.Providers.Bathymetry
{
    internal static class RegionalBathymetry
    {
        public const string NoaaCredit = "NOAA National Centers for Environmental Information, Continuously Updated Digital Elevation Model (CUDEM)";
        public const string EmodnetCredit = "EMODnet Bathymetry Consortium, EMODnet Digital Bathymetry (DTM)";

        // Restrict the worldwide service to the US CUDEM product and its consistent vertical datum.
        // Other datasets in the global mosaic have their own vertical references and terms.
        private const string CudemMosaic = "{\"mosaicMethod\":\"esriMosaicAttribute\",\"sortField\":\"CellsizeArcseconds\","
            + "\"sortValue\":0,\"ascending\":true,\"where\":\"Category=1 AND Name LIKE 'ncei19_%' AND VerticalDatum = 'NAVD 88'\"}";

        private static readonly RateLimitPolicy Limit = new RateLimitPolicy(1, TimeSpan.FromSeconds(1), 1, TimeSpan.FromSeconds(45), 64L * 1024 * 1024);
        private static readonly DownloadBudget Budget = new DownloadBudget(TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(35),
            TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45));

        private static readonly ProviderDescriptor Noaa = new ProviderDescriptor(
            new ProviderId("noaa-ncei"), new DatasetId("cudem-1-9-arc-second"), "rolling",
            new[] { ProviderLayerKind.Elevation }, ProviderCoverage.Regional(18d, 72d, new LongitudeInterval(-180d, -65d)),
            3d, ProviderAuthorityTier.NationalAuthoritative, 0, CredentialRequirement.None, Limit,
            new LicenseDescriptor("noaa-public-domain", LicenseClass.PublicDomain,
                "https://www.ncei.noaa.gov/access/search/datasets/continuously-updated-digital-elevation-model/", NoaaCredit));

        private static readonly ProviderDescriptor Emodnet = new ProviderDescriptor(
            new ProviderId("emodnet"), new DatasetId("dtm-mean-lat"), "2024",
            new[] { ProviderLayerKind.Elevation }, ProviderCoverage.Regional(15d, 90d, new LongitudeInterval(-36d, 43d)),
            115d, ProviderAuthorityTier.NationalAuthoritative, 0, CredentialRequirement.None, Limit,
            new LicenseDescriptor("CC-BY-4.0", LicenseClass.AttributionRequired, "https://doi.org/10.12770/cf51df64-56f9-4a99-b1aa-36b8d7b743a1", EmodnetCredit));

        public static ProviderDescriptor? For(MapCoordinateContext context)
        {
            if (context.ProviderQueryEnvelope.CrossesAntimeridian) return null;
            if (Emodnet.Coverage.Covers(context.AreaOfInterest)) return Emodnet;
            return Noaa.Coverage.Covers(context.AreaOfInterest) ? Noaa : null;
        }

        public static string Name(ProviderDescriptor provider) => provider == Noaa ? "NOAA NCEI CUDEM" : "EMODnet Digital Bathymetry";

        public static string Datum(ProviderDescriptor provider) => provider == Noaa ? "NAVD 88" : "Lowest Astronomical Tide";

        public static async Task<TerrainGrid> SampleAsync(ProviderDescriptor provider, MapCoordinateContext context,
            int resolution, ISourceData source, CancellationToken token)
        {
            GeographicEnvelope env = context.ProviderQueryEnvelope;
            LongitudeInterval lon = env.LongitudeIntervals[0];
            double west = lon.WestDegrees, south = env.SouthDegrees, east = lon.EastDegrees, north = env.NorthDegrees;
            string bbox = FormattableString.Invariant($"{west:R},{south:R},{east:R},{north:R}");
            // A single bounded response resolves coastal features without downloading native 3 m tiles for the entire world square.
            int size = Math.Min(2048, resolution);
            string uri = provider == Noaa
                ? "https://gis.ngdc.noaa.gov/arcgis/rest/services/DEM_mosaics/DEM_global_mosaic/ImageServer/exportImage"
                    + FormattableString.Invariant($"?bbox={bbox}&bboxSR=4326&imageSR=4326&size={size},{size}")
                    + "&adjustAspectRatio=false&format=tiff&pixelType=F32&noData=-99999&interpolation=RSP_BilinearInterpolation&f=image"
                    + "&mosaicRule=" + Uri.EscapeDataString(CudemMosaic)
                : EmodnetUri(west, south, east, north);

            var identity = new ProviderRequestIdentity(provider, "GET", "bathymetry-bbox/" + bbox,
                new Dictionary<string, string> { { "output", uri } });
            var request = new DownloadRequestSpec(identity, _ => new HttpRequestMessage(HttpMethod.Get, uri)) { Budget = Budget };
            SourceResponse response = await source.FetchAsync(request, token).ConfigureAwait(false);
            if (!response.Succeeded) throw new IOException(response.Failure);
            // The preview needs this exact raster contract and coverage.
            if (response.IsStandIn) throw new IOException(response.Note);

            var metadata = new TerrainSourceMetadata(provider.ProviderId.Value, provider.DatasetId.Value, provider.DatasetVersion,
                TerrainSourceCrs.Epsg4326, Datum(provider), "metres", provider.NominalResolutionMeters!.Value, "GeoTIFF");
            using Stream stream = response.OpenRead();
            TerrainRaster raster = new GeoTiffFloat32Decoder().Decode(stream, metadata, west, south, east, north, provider == Noaa ? size : TerrainSampler.ProductionSize);
            if (raster.Metadata.GeoreferencingSource == "request-envelope-fallback")
                throw new InvalidDataException("the GeoTIFF had no supported georeferencing");

            // Zero marks water with no usable depth. A zero (or positive) height cannot deepen the shelf.
            return new TerrainSampler { MeshToleranceMetres = 0.1d }.Sample(context, raster, resolution, resolution,
                0, TerrainResamplingKernel.Bilinear, 0f, token).Grid;
        }

        private static string EmodnetUri(double west, double south, double east, double north)
        {
            // WCS snaps the subset to its native grid. Include one cell for interpolation at the edge.
            const double cellDegrees = 1d / 960d;
            LongitudeInterval coverage = Emodnet.Coverage.LongitudeIntervals[0];
            west = Math.Max(coverage.WestDegrees, west - cellDegrees);
            east = Math.Min(coverage.EastDegrees, east + cellDegrees);
            south = Math.Max(Emodnet.Coverage.MinLatitude, south - cellDegrees);
            north = Math.Min(Emodnet.Coverage.MaxLatitude, north + cellDegrees);
            return "https://ows.emodnet-bathymetry.eu/wcs?service=WCS&version=2.0.1&request=GetCoverage&coverageId=emodnet__mean"
                + FormattableString.Invariant($"&subset=Lat({south:R},{north:R})&subset=Long({west:R},{east:R})&format=image/tiff");
        }
    }
}
