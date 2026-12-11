using System;
using System.Collections.Generic;
using System.IO;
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
    internal static partial class NationalTerrain
    {
        private const string MercatorCrs = "http://www.opengis.net/def/crs/EPSG/0/3857";
        private const string FrenchLidarLayer = "IGNF_LIDAR-HD_MNT_ELEVATION.ELEVATIONGRIDCOVERAGE.WGS84G";
        private static readonly ProviderDescriptor France = Regional("ign-fr-lidar-hd", FrenchLidarLayer, "wms-r-1.3.0",
            41, 51.2, -5.3, 9.7, 0.5, new LicenseDescriptor("etalab-2.0", LicenseClass.AttributionRequired,
                "https://www.data.gouv.fr/pages/legal/licences/etalab-2-0",
                "Institut national de l'information géographique et forestière (IGN), MNT LiDAR HD, https://www.data.gouv.fr/datasets/mnt-lidar-hd"));

        private static readonly ProviderDescriptor England = Regional("environment-agency-dtm", "lidar-composite-dtm-1m", "2025",
            49.943, 55.816, -6.236, 2.072, 1, new LicenseDescriptor("OGL-UK-3.0", LicenseClass.AttributionRequired,
                "https://www.nationalarchives.gov.uk/doc/open-government-licence/version/3/",
                "© Environment Agency copyright and/or database right 2025. All rights reserved. " +
                "Contains public sector information licensed under the Open Government Licence v3.0"));

        private static readonly ProviderDescriptor Spain = Regional("ign-es-mdt05", "elevacion4258_5", "pnoa-mdt05-cob1-wcs-2.0.1",
            27.63, 43.93, -18.21, 4.94, 5, new LicenseDescriptor("CC-BY-4.0", LicenseClass.AttributionRequired,
                "https://www.ign.es/web/politica-datos",
                "Obra derivada de MDT05-cob1 2008-2015 CC-BY 4.0 scne.es (https://www.scne.es/tablaProductos.php)"));

        private static readonly ProviderDescriptor Norway = Regional("kartverket-dtm", "ndh-dtm", "hoydedata-imageserver",
            57.9, 71.3, 4, 31.3, 1, new LicenseDescriptor("CC-BY-4.0", LicenseClass.AttributionRequired,
                "https://www.kartverket.no/en/api-and-data/terms-of-use",
                "©Kartverket, Nasjonal detaljert høydemodell (https://hoydedata.no)"));

        private static readonly ProviderDescriptor NorthRhineWestphalia = Regional("geobasis-nrw", "nw_dgm", "dgm1-wcs-2.0.1",
            50.3, 52.6, 5.8, 9.5, 1, new LicenseDescriptor("dl-de-zero-2.0", LicenseClass.PublicDomain,
                "https://www.govdata.de/dl-de/zero-2-0", "Geobasis NRW / Bezirksregierung Köln"));

        private static IEnumerable<ProviderDescriptor> RegionalSources => new[] { France, England, Spain, Norway, NorthRhineWestphalia };
        private static string RegionalName(ProviderDescriptor provider)
        {
            if (provider == France) return "IGN LiDAR HD MNT";
            if (provider == England) return "Environment Agency 1 m DTM";
            if (provider == Spain) return "IGN MDT05";
            if (provider == Norway) return "Kartverket DTM";
            return "Geobasis NRW DGM1";
        }

        private static ProviderDescriptor Regional(string provider, string dataset, string version, double south, double north,
            double west, double east, double resolution, LicenseDescriptor licence) =>
            new ProviderDescriptor(new ProviderId(provider), new DatasetId(dataset), version, new[] { ProviderLayerKind.Elevation },
                ProviderCoverage.Regional(south, north, new LongitudeInterval(west, east)), resolution,
                ProviderAuthorityTier.NationalAuthoritative, 0, CredentialRequirement.None,
                new RateLimitPolicy(1, TimeSpan.FromMilliseconds(250), 1, TimeSpan.FromSeconds(40), 48 * 1024 * 1024), licence);

        private static async Task<(TerrainRaster Raster, string? TileIssue)> ReadRegionalAsync(ProviderDescriptor provider,
            MapCoordinateContext context, ISourceData source, CancellationToken token)
        {
            var (west, south, east, north) = Bounds(context);
            // Include two source pixels around the playable bounds for edge sampling. Bound the
            // raster independently of the map width so a wide Import still uses one request.
            const int maxSize = 1600;
            double latFactor = LatitudeFactor(context);
            double spacing = Math.Max(provider.NominalResolutionMeters!.Value,
                Math.Max(east - west, north - south) * latFactor / (maxSize - 4));
            double pixel = spacing / latFactor;
            int width = Math.Min(maxSize, (int)Math.Ceiling((east - west) / pixel) + 4);
            int height = Math.Min(maxSize, (int)Math.Ceiling((north - south) / pixel) + 4);
            west -= 2 * pixel;
            south -= 2 * pixel;
            east += 2 * pixel;
            north += 2 * pixel;

            string bbox = Invariant($"{west:F2},{south:F2},{east:F2},{north:F2}");
            string url;
            string vertical;
            if (provider == France)
            {
                url = Invariant($"https://data.geopf.fr/wms-r?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={FrenchLidarLayer}&STYLES=&CRS=EPSG:3857&BBOX={bbox}&WIDTH={width}&HEIGHT={height}&FORMAT=image%2Fgeotiff");
                vertical = "NGF-IGN69 or IGN78 (Corsica)";
            }
            else if (provider == England)
            {
                const string service = "https://utility.arcgis.com/usrsvcs/servers/f9c4694d7d5140638536c4afe4119e6d/rest/services/LIDAR/LIDAR_Composite_1m_DTM/ImageServer";
                url = ExportImage(service, bbox, width, height);
                vertical = "ODN (Ordnance Datum Newlyn)";
            }
            else if (provider == Spain)
            {
                const string service = "https://servicios.idee.es/wcs-inspire/mdt?service=WCS&version=2.0.1&request=GetCoverage&coverageId=Elevacion4258_5";
                var sw = WebMercator.Inverse(new ProjectedCoordinate(west, south));
                var ne = WebMercator.Inverse(new ProjectedCoordinate(east, north));
                url = service + Invariant($"&subset=lat({sw.LatitudeDegrees:F7},{ne.LatitudeDegrees:F7})&subset=long({sw.LongitudeDegrees:F7},{ne.LongitudeDegrees:F7})")
                    + Invariant($"&format=image/tiff&outputCrs={MercatorCrs}&scaleSize=lat({height}),long({width})");
                vertical = "orthometric heights (Alicante datum on mainland Spain)";
            }
            else if (provider == Norway)
            {
                url = ExportImage("https://hoydedata.no/arcgis/rest/services/DTM/ImageServer", bbox, width, height);
                vertical = "NN2000";
            }
            else
            {
                const string service = "https://wcs.nrw.de/geobasis/wcs_nw_dgm?service=WCS&version=2.0.1&request=GetCoverage&coverageId=nw_dgm";
                url = service + Invariant($"&subsettingCrs={MercatorCrs}&outputCrs={MercatorCrs}&subset=x({west:F2},{east:F2})&subset=y({south:F2},{north:F2})")
                    + Invariant($"&format=image/tiff&scaleSize=x({width}),y({height})");
                vertical = "DHHN2016";
            }
            var request = Request(provider, url.Substring(url.IndexOf('?') + 1), url);
            request.Budget = new DownloadBudget(TimeSpan.FromSeconds(65), TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60));
            SourceResponse response = await source.FetchAsync(request, token).ConfigureAwait(false);
            if (!response.Succeeded) throw new IOException("elevation download failed (" + response.Failure.TrimEnd('.') + ")");

            using Stream stream = response.OpenRead();
            bool signedInt16 = provider == Spain;
            // shortcut: these services encode missing terrain as zero without a separate mask.
            // Use global heights for zeros until a coverage mask can distinguish valid 0 m samples.
            bool zeroIsMissing = signedInt16 || provider == Norway;
            var metadata = Metadata(provider, vertical, spacing, "national GeoTIFF");
            return (new GeoTiffFloat32Decoder().Decode(stream, metadata, double.NaN, double.NaN, double.NaN, double.NaN,
                maxSize + 2, sample => sample < -10000 || sample > 10000 || (zeroIsMissing && sample == 0),
                allowSignedInt16: signedInt16), null);
        }

        private static string ExportImage(string service, string bbox, int width, int height) =>
            service + Invariant($"/exportImage?bbox={bbox}&bboxSR=3857&imageSR=3857&size={width},{height}&f=image&format=tiff&pixelType=F32&interpolation=RSP_NearestNeighbor");
    }
}
