using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.OSM;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.RateLimiting;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    internal static class TransitStopsLayer
    {
        private const string QueryVersion = "osm-transit-stops-xml/1";
        private static readonly ProviderDescriptor Descriptor = new ProviderDescriptor(
            new ProviderId("openstreetmap"), new DatasetId("osm-transit-stops"), OpenStreetMapTransportProvider.DatasetVersion,
            new[] { ProviderLayerKind.Transportation }, ProviderCoverage.Global, null, ProviderAuthorityTier.Community, 0,
            CredentialRequirement.None, new RateLimitPolicy(1, TimeSpan.FromSeconds(1), 3, TimeSpan.FromSeconds(120), 16 * 1024 * 1024),
            new LicenseDescriptor("ODbL-1.0", LicenseClass.ShareAlike, "https://www.openstreetmap.org/copyright", "© OpenStreetMap contributors"),
            new Dictionary<string, string> { { "queryContract", QueryVersion } });

        internal static async Task<TransitStopsPlan> PlanAsync(ImportRequest request, MapCoordinateContext context, ISourceData source,
            List<ReportEntry> entries, List<string> notes, CancellationToken token)
        {
            Uri[] endpoints = OverpassEndpointPool.Resolve(OpenStreetMapTransportProvider.DefaultEndpoint, OpenStreetMapTransportProvider.DefaultEndpoint);
            GeographicEnvelope envelope = context.ProviderQueryEnvelope;
            var stops = new Dictionary<string, (TransitStopsPlan.Source? Stop, string? Reason)>(StringComparer.Ordinal);
            foreach (LongitudeInterval interval in envelope.LongitudeIntervals)
            {
                string bounds = string.Join(",", new[] { envelope.SouthDegrees, interval.WestDegrees, envelope.NorthDegrees, interval.EastDegrees }.Select(StreetTrees.F));
                string box = "(" + bounds + ")";
                string query = "[out:xml][timeout:60];(" +
                    "nwr[highway=bus_stop]" + box + ";nwr[railway=tram_stop]" + box + ";nwr[amenity=bus_station]" + box + ";" +
                    "nwr[public_transport~\"^(platform|stop_position|station)$\"][bus=yes]" + box + ";" +
                    "nwr[public_transport~\"^(platform|stop_position|station)$\"][tram=yes]" + box + ";" +
                    ");out center;";
                var identity = new ProviderRequestIdentity(Descriptor, "POST", "overpass-bbox/" + bounds, new Dictionary<string, string>
                {
                    { "format", "osm-xml-0.6" }, { "queryContract", QueryVersion }, { "querySha256", StreetTrees.Sha256(query) }, { "cacheEpoch", "import" }
                });
                SourceResponse response = await source.FetchAsync(new DownloadRequestSpec(identity, endpoints, u => StreetTrees.Post(u, query)), token).ConfigureAwait(false);
                if (!response.Succeeded) throw new IOException("the OpenStreetMap transit stops download failed: " + response.Failure);
                if (response.IsStandIn) notes.Add("Transit stops came from " + response.Note);
                using (Stream stream = response.OpenRead())
                using (XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit }))
                {
                    XElement root = XDocument.Load(reader).Root ?? throw new IOException("the transit stops download was empty");
                    if (root.Name != "osm" || root.Element("remark") != null)
                        throw new IOException("OpenStreetMap returned an incomplete transit stops response");
                    foreach (XElement element in root.Elements())
                    {
                        token.ThrowIfCancellationRequested();
                        Read(element);
                    }
                }
            }

            var queue = new List<TransitStopsPlan.Source>();
            foreach (var entry in stops)
            {
                if (entry.Value.Stop is TransitStopsPlan.Source stop)
                {
                    queue.Add(stop);
                    entries.Add(new ReportEntry(Outcome.Built, entry.Key, string.Empty));
                }
                else
                    entries.Add(new ReportEntry(Outcome.Skipped, entry.Key, entry.Value.Reason!));
            }
            TransitMode selected = (request.Includes(Layer.Roads) ? TransitMode.Bus : TransitMode.None)
                | (request.Includes(Layer.Rail) ? TransitMode.Tram : TransitMode.None);
            return new TransitStopsPlan(queue, selected);

            void Read(XElement element)
            {
                string kind = element.Name.LocalName;
                if (kind != "node" && kind != "way" && kind != "relation") return;
                string? id = (string?)element.Attribute("id");
                if (id == null) return;
                string? Tag(string name) => (string?)element.Elements("tag").FirstOrDefault(t => (string?)t.Attribute("k") == name)?.Attribute("v");
                string? type = Tag("public_transport");
                bool station = type == "station" || Tag("amenity") == "bus_station";
                string feature = "osm:" + kind + ":" + id;
                if (station)
                {
                    stops[feature] = (null, "a station building needs its own connected terminal; no supported station layout");
                    return;
                }
                TransitMode mode = (Tag("highway") == "bus_stop" || Tag("bus") == "yes" ? TransitMode.Bus : TransitMode.None)
                    | (Tag("railway") == "tram_stop" || Tag("tram") == "yes" ? TransitMode.Tram : TransitMode.None);
                XElement? location = kind == "node" ? element : element.Element("center");
                if (double.TryParse((string?)location?.Attribute("lat"), NumberStyles.Float, CultureInfo.InvariantCulture, out double latitude)
                    && double.TryParse((string?)location?.Attribute("lon"), NumberStyles.Float, CultureInfo.InvariantCulture, out double longitude)
                    && latitude >= -90d && latitude <= 90d && longitude >= -180d && longitude <= 180d)
                {
                    Cs2HorizontalCoordinate point = context.RealToCS2(new Wgs84Coordinate(latitude, longitude));
                    double half = request.MapSizeMetres * 0.5d;
                    stops[feature] = Math.Abs(point.X) > half || Math.Abs(point.Z) > half
                        ? (null, "outside the playable map")
                        : (new TransitStopsPlan.Source(feature, new RoadPoint(point.X, point.Z), mode, type == "stop_position"), null);
                }
                else
                    stops[feature] = (null, "the source feature has no mapped position");
            }
        }
    }
}
