using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Providers.Core;
using WorldEngine.Core.Providers.Credentials;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Providers.OSM;
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.RateLimiting;

namespace WorldEngine.Core.Import
{
    /// <summary>One mapped surface parking area: its OpenStreetMap way, its outline in CS2 metres and its layout.</summary>
    public sealed class ParkingArea
    {
        internal ParkingArea(long wayId, ParkingLotLayout layout, IReadOnlyList<IReadOnlyList<RoadPoint>> mappedAisles) { WayId = wayId; Layout = layout; MappedAisles = mappedAisles; }
        /// <summary>The mapped parking aisles with a point inside the lot, for laying it out again with the game's own sizes.</summary>
        public IReadOnlyList<IReadOnlyList<RoadPoint>> MappedAisles { get; private set; }
        /// <summary>True when the lot has no mapped aisle and <see cref="ParkingAisles"/> drew its aisles: they then stand in <see cref="MappedAisles"/>.</summary>
        public bool DrawnAisles { get; private set; }
        /// <summary>Lays the lot out again on the aisles given, which are built as roads.</summary>
        internal void UseAisles(IReadOnlyList<IReadOnlyList<RoadPoint>> lines, bool drawn)
        {
            MappedAisles = lines; DrawnAisles = drawn;
            Layout = ParkingLots.Layout(Layout.Outline, lines, ParkingAisles.GameSpec());
        }
        public long WayId { get; }
        public string SourceId => "osm:way:" + WayId.ToString(CultureInfo.InvariantCulture);
        public ParkingLotLayout Layout { get; private set; }
    }

    /// <summary>
    /// The surface parking areas OpenStreetMap maps over the map (closed ways tagged amenity=parking) with
    /// the parking aisles mapped inside them (highway=service, service=parking_aisle), each laid out by
    /// <see cref="ParkingLots"/>. Parking buildings and underground parking are not surface lots and are
    /// counted apart; areas mapped as multipolygon relations are not downloaded yet.
    /// On trial (experiments.txt "parking=on"): the lots are planned and reported, nothing is built yet.
    /// </summary>
    public sealed class ParkingAreas
    {
        /// <summary>Off unless a trial turns it on: the game side that builds the lots does not exist yet.</summary>
        public static bool Enabled;

        /// <summary>Trial (experiments.txt "parking=build"): one laid-out lot is also built in the game, to look at.</summary>
        public static bool BuildOne;

        /// <summary>Trial (experiments.txt "parking=all"): every lot laid out on a mapped aisle is built.</summary>
        public static bool BuildAll;

        /// <summary>The areas of the last download, for the game side of the trial.</summary>
        public static ParkingAreas? Latest;

        private ParkingAreas(IReadOnlyList<ParkingArea> areas, int notSurface, int open)
        {
            Areas = areas; NotSurface = notSurface; NotClosed = open;
        }

        public const int DefaultLotLimit = 280;
        public const int DefaultStallLimit = 96_000;
        public const int DefaultStallsPerLotLimit = 1_500;

        /// <summary>Ticket #125 measurement (experiments.txt "parkinglots=N", "parkingstalls=N", "parkingperlot=N"): the trial limits.</summary>
        public static int TrialLotLimit = DefaultLotLimit, TrialStallLimit = DefaultStallLimit, TrialStallsPerLotLimit = DefaultStallsPerLotLimit;

        /// <summary>Ticket #125 measurement (experiments.txt "parkingorder=smallest"): fill the budget with the smallest lots first.</summary>
        public static bool SmallestFirst;

        /// <summary>Puts the limits back to the defaults (each Import, before experiments.txt is read).</summary>
        public static void ResetLimits()
        {
            TrialLotLimit = DefaultLotLimit; TrialStallLimit = DefaultStallLimit; TrialStallsPerLotLimit = DefaultStallsPerLotLimit; SmallestFirst = false;
        }

        public IReadOnlyList<ParkingArea> Areas { get; }
        public IReadOnlyList<ParkingArea> TrialLots { get; private set; } = Array.Empty<ParkingArea>();
        public int OutsideTrialLimit { get; private set; }
        public int LayoutSkipped { get; private set; }

        // Use the same selection for the new aisle roads and the lots those roads serve.
        internal ParkingAreas LimitTrial()
        {
            IEnumerable<ParkingArea> usable = Areas.Where(area => area.Layout.Skipped.Length == 0);
            ParkingArea[] laid = (SmallestFirst ? usable.OrderBy(area => area.Layout.Stalls.Count) : usable.OrderByDescending(area => area.Layout.Stalls.Count))
                .ThenBy(area => area.WayId).ToArray();
            var selected = new List<ParkingArea>();
            int stalls = 0;
            foreach (ParkingArea area in laid)
            {
                if (selected.Count >= TrialLotLimit || stalls >= TrialStallLimit) break;
                selected.Add(area);
                stalls += Math.Min(area.Layout.Stalls.Count, TrialStallsPerLotLimit);
            }
            TrialLots = selected;
            OutsideTrialLimit = laid.Length - selected.Count;
            LayoutSkipped = Areas.Count - laid.Length;
            return new ParkingAreas(selected, 0, 0);
        }

        // Saved separately from road outcomes so a parking lot never counts as a road.
        internal const string LotPrefix = "Parking lot osm:way:";
        public IEnumerable<string> TrialNotes(IReadOnlyDictionary<long, (int Linked, string Detail)> readback, string failure)
        {
            var selected = new HashSet<long>(TrialLots.Select(a => a.WayId));
            foreach (ParkingArea area in Areas)
            {
                string prefix = "Parking lot " + area.SourceId + ": ";
                if (readback.TryGetValue(area.WayId, out var result))
                    yield return prefix + (result.Linked > 0 ? "Built, " : "Skipped, ") + result.Detail;
                else
                {
                    string reason = selected.Contains(area.WayId) ? failure
                        : area.Layout.Skipped.Length > 0 ? area.Layout.Skipped : "outside the trial limit";
                    yield return prefix + "Skipped, " + reason;
                }
            }
        }

        /// <summary>Parking mapped as a building, multi-storey, underground or on a roof.</summary>
        public int NotSurface { get; }
        /// <summary>Ways tagged as parking whose outline does not close.</summary>
        public int NotClosed { get; }

        /// <summary>A line for the report: how many lots were laid out and why the others were not.</summary>
        public string ReportLine()
        {
            ParkingArea[] laid = Areas.Where(a => a.Layout.Skipped.Length == 0).ToArray();
            string line = "Parking lots (planned only, not built yet): " + Areas.Count.ToString("N0", CultureInfo.InvariantCulture) + " mapped surface lots, "
                + laid.Length.ToString("N0", CultureInfo.InvariantCulture) + " laid out with " + laid.Sum(a => a.Layout.Stalls.Count).ToString("N0", CultureInfo.InvariantCulture) + " stalls ("
                + laid.Count(a => !a.DrawnAisles && a.Layout.Aisles.Any(x => x.Mapped)).ToString("N0", CultureInfo.InvariantCulture) + " on their mapped aisles, "
                + laid.Count(a => a.DrawnAisles).ToString("N0", CultureInfo.InvariantCulture) + " on aisles the mod built)";
            foreach (var group in Areas.Where(a => a.Layout.Skipped.Length != 0).GroupBy(a => a.Layout.Skipped).OrderByDescending(g => g.Count()))
                line += "; " + group.Count().ToString("N0", CultureInfo.InvariantCulture) + " left out: " + group.Key;
            if (NotSurface > 0) line += "; " + NotSurface.ToString("N0", CultureInfo.InvariantCulture) + " parking buildings or underground parking not drawn as lots";
            if (NotClosed > 0) line += "; " + NotClosed.ToString("N0", CultureInfo.InvariantCulture) + " with an outline that does not close";
            return line;
        }

        // ---- The OpenStreetMap download --------------------------------------------------------

        private const string QueryContractVersion = "osm-parking-overpass-xml/1";
        private const string CacheEpoch = "worldengine-parking/1";

        private static readonly ProviderDescriptor Descriptor = new ProviderDescriptor(
            new ProviderId("openstreetmap"), new DatasetId("osm-parking"), OpenStreetMapTransportProvider.DatasetVersion,
            new[] { ProviderLayerKind.Vegetation }, ProviderCoverage.Global, null, ProviderAuthorityTier.Community, 0,
            CredentialRequirement.None,
            new RateLimitPolicy(1, TimeSpan.FromSeconds(1), 3, TimeSpan.FromSeconds(120), 64L * 1024L * 1024L),
            new LicenseDescriptor("ODbL-1.0", LicenseClass.ShareAlike, "https://www.openstreetmap.org/copyright", "© OpenStreetMap contributors"),
            new Dictionary<string, string> { { "format", "OSM XML 0.6" }, { "semantics", "amenity=parking,service=parking_aisle" }, { "queryContract", QueryContractVersion } });

        /// <summary>The mapped parking areas over the map from OpenStreetMap (Overpass), laid out; throws when the download fails.</summary>
        internal static async Task<ParkingAreas> DownloadAsync(MapCoordinateContext context, ISourceData source, CancellationToken token)
        {
            Uri[] endpoints = OverpassEndpointPool.Resolve(OpenStreetMapTransportProvider.DefaultEndpoint, OpenStreetMapTransportProvider.DefaultEndpoint);
            GeographicEnvelope envelope = context.ProviderQueryEnvelope;
            var raw = new RawParking();
            RoadPoint Project(double lat, double lon)
            {
                Cs2HorizontalCoordinate c = context.RealToCS2(new Wgs84Coordinate(lat, lon));
                return new RoadPoint(c.X, c.Z);
            }
            foreach (LongitudeInterval interval in envelope.LongitudeIntervals)
            {
                string bbox = StreetTrees.F(envelope.SouthDegrees) + "," + StreetTrees.F(interval.WestDegrees) + "," + StreetTrees.F(envelope.NorthDegrees) + "," + StreetTrees.F(interval.EastDegrees);
                string query = "[out:xml][timeout:90];\n(\n  way[\"amenity\"=\"parking\"](" + bbox + ");\n  way[\"highway\"=\"service\"][\"service\"=\"parking_aisle\"](" + bbox + ");\n);\n(._;>;);\nout body;\n";
                var identity = new ProviderRequestIdentity(Descriptor, "POST", "overpass-bbox/" + bbox, new Dictionary<string, string>
                {
                    { "format", "osm-xml-0.6" }, { "queryContract", QueryContractVersion }, { "querySha256", StreetTrees.Sha256(query) }, { "cacheEpoch", CacheEpoch }
                });
                SourceResponse response = await source.FetchAsync(new DownloadRequestSpec(identity, endpoints, server => StreetTrees.Post(server, query)), token).ConfigureAwait(false);
                if (!response.Succeeded) throw new IOException(response.Failure);
                using (Stream stream = response.OpenRead()) Read(stream, Project, raw, token);
            }
            return Latest = Build(raw, token);
        }

        /// <summary>What an answer holds before layout: lot outlines by way, aisle lines, and the counts of what is not a surface lot.</summary>
        internal sealed class RawParking
        {
            public readonly Dictionary<long, RoadPoint[]> Lots = new Dictionary<long, RoadPoint[]>();
            public readonly Dictionary<long, RoadPoint[]> Aisles = new Dictionary<long, RoadPoint[]>();
            public int NotSurface, NotClosed;
        }

        /// <summary>Lays every lot out with the aisles that have a point inside it.</summary>
        internal static ParkingAreas Build(RawParking raw, CancellationToken token)
        {
            var areas = new List<ParkingArea>();
            foreach (KeyValuePair<long, RoadPoint[]> lot in raw.Lots.OrderBy(l => l.Key))
            {
                token.ThrowIfCancellationRequested();
                RoadPoint[] ring = lot.Value.Take(lot.Value.Length - 1).ToArray();
                double minX = ring.Min(p => p.X), maxX = ring.Max(p => p.X), minZ = ring.Min(p => p.Z), maxZ = ring.Max(p => p.Z);
                RoadPoint[][] inside = raw.Aisles.Values
                    .Where(a => a.Any(p => p.X >= minX && p.X <= maxX && p.Z >= minZ && p.Z <= maxZ && ParkingLots.Inside(ring, p))).ToArray();
                areas.Add(new ParkingArea(lot.Key, ParkingLots.Layout(lot.Value, inside, ParkingAisles.GameSpec()), inside));
            }
            return new ParkingAreas(areas, raw.NotSurface, raw.NotClosed);
        }

        /// <summary>Reads the parking areas and parking aisles of an OpenStreetMap XML answer.</summary>
        internal static void Read(Stream stream, Func<double, double, RoadPoint> project, RawParking raw, CancellationToken token)
        {
            var nodes = new Dictionary<long, RoadPoint>();
            var ways = new List<(long Id, List<long> Refs, Dictionary<string, string> Tags)>();
            using (XmlReader x = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true }))
            {
                (long Id, List<long> Refs, Dictionary<string, string> Tags)? way = null;
                while (x.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (x.NodeType == XmlNodeType.EndElement)
                    {
                        if (x.Name == "way" && way.HasValue) { ways.Add(way.Value); way = null; }
                        continue;
                    }
                    if (x.NodeType != XmlNodeType.Element) continue;
                    switch (x.Name)
                    {
                        case "node":
                            nodes[long.Parse(x.GetAttribute("id"), CultureInfo.InvariantCulture)] =
                                project(double.Parse(x.GetAttribute("lat"), CultureInfo.InvariantCulture), double.Parse(x.GetAttribute("lon"), CultureInfo.InvariantCulture));
                            break;
                        case "way":
                            way = (long.Parse(x.GetAttribute("id"), CultureInfo.InvariantCulture), new List<long>(), new Dictionary<string, string>());
                            if (x.IsEmptyElement) { ways.Add(way.Value); way = null; }
                            break;
                        case "nd":
                            way?.Refs.Add(long.Parse(x.GetAttribute("ref"), CultureInfo.InvariantCulture));
                            break;
                        case "tag":
                            if (way.HasValue) way.Value.Tags[x.GetAttribute("k")] = x.GetAttribute("v");
                            break;
                    }
                }
            }
            foreach ((long id, List<long> refs, Dictionary<string, string> tags) in ways)
            {
                RoadPoint[] line = refs.Where(nodes.ContainsKey).Select(r => nodes[r]).ToArray();
                tags.TryGetValue("amenity", out string? amenity);
                if (amenity == "parking")
                {
                    tags.TryGetValue("parking", out string? kind);
                    if (tags.ContainsKey("building") || kind == "multi-storey" || kind == "underground" || kind == "rooftop" || kind == "sheds" || kind == "carports" || kind == "garage_boxes")
                        raw.NotSurface++;
                    else if (refs.Count < 4 || refs[0] != refs[refs.Count - 1] || line.Length != refs.Count) raw.NotClosed++;
                    else raw.Lots[id] = line;
                }
                else if (tags.TryGetValue("service", out string? service) && service == "parking_aisle" && line.Length >= 2
                    && !tags.ContainsKey("tunnel") && !(tags.TryGetValue("layer", out string? layer) && layer != "0"))
                    raw.Aisles[id] = line;
            }
        }
    }
}
