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
using WorldEngine.Core.Providers.Provenance;
using WorldEngine.Core.Providers.RateLimiting;
using WorldEngine.Core.Providers.OSM;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport.Geometry;

namespace WorldEngine.Core.Import
{
    /// <summary>The measured capability of a drawable vanilla fence or hedge prefab.</summary>
    public sealed class FencePrefabCapability
    {
        public FencePrefabCapability(string prefabId, double minimumLength, double halfWidth)
        {
            PrefabId = prefabId;
            MinimumLength = minimumLength;
            HalfWidth = halfWidth;
        }

        public string PrefabId { get; }
        public double MinimumLength { get; }
        public double HalfWidth { get; }
    }

    public static class FencePlacementReport
    {
        /// <summary>Reports source ways whose full planned course was not found among newly placed fence edges.</summary>
        public static ImportReport WithFenceReadback(this ImportReport report, RoadsPlan plan,
            IEnumerable<(string PrefabId, IReadOnlyList<RoadPoint> Points)> placed)
        {
            var byPrefab = new Dictionary<string, PathClashes.Grid>(StringComparer.Ordinal);
            foreach (var edge in placed)
            {
                if (!byPrefab.TryGetValue(edge.PrefabId, out PathClashes.Grid? grid))
                    byPrefab[edge.PrefabId] = grid = new PathClashes.Grid();
                for (int i = 1; i < edge.Points.Count; i++) grid.AddSegment(null, edge.Points[i - 1], edge.Points[i], 0);
            }
            var missing = new HashSet<string>(StringComparer.Ordinal);
            foreach (RoadSubmission piece in plan.Submissions)
            {
                if (!byPrefab.TryGetValue(piece.PrefabId, out PathClashes.Grid? grid)) { missing.Add(piece.Feature); continue; }
                int samples = Math.Max(1, (int)Math.Ceiling(RoadsFinish.LengthOf(piece) / 2));
                for (int i = 0; i <= samples; i++)
                    if (!grid.Touches(RoadsFinish.PointAt(piece, i / (double)samples), 0.5, null))
                    {
                        missing.Add(piece.Feature);
                        break;
                    }
            }
            return new ImportReport(report.Layers.Select(layer => layer.Layer != Layer.Fences ? layer : new LayerReport(layer.Layer,
                layer.Entries.Select(entry => entry.Outcome == Outcome.Built && missing.Contains(entry.Feature)
                    ? new ReportEntry(Outcome.Skipped, entry.Feature, "the full mapped line could not be confirmed in the game", entry.Count)
                    : entry), layer.Notes)));
        }
    }

    internal static class FencesLayer
    {
        private const string Contract = "osm-fences-and-blocks/2";
        internal const string MissingTileNote = "Missing fence and hedge data in tile ";
        private static readonly Uri NorthAmericaMirror = new Uri("https://ovp.dresel.systems/api-na/interpreter");
        private static readonly string[] BuiltUpUses = { "residential", "commercial", "retail", "industrial", "garages" };
        private static readonly ProviderDescriptor Descriptor = new ProviderDescriptor(
            new ProviderId("openstreetmap"), new DatasetId("osm-fences-and-blocks"), OpenStreetMapTransportProvider.DatasetVersion,
            new[] { ProviderLayerKind.Vegetation }, ProviderCoverage.Global, null, ProviderAuthorityTier.Community, 0,
            CredentialRequirement.None,
            new RateLimitPolicy(1, TimeSpan.FromSeconds(1), 3, TimeSpan.FromSeconds(120), 64L * 1024L * 1024L),
            new LicenseDescriptor("ODbL-1.0", LicenseClass.ShareAlike, "https://www.openstreetmap.org/copyright", "© OpenStreetMap contributors"),
            new Dictionary<string, string> { { "queryContract", Contract } });

        internal static readonly TimeSpan DownloadLimit = TimeSpan.FromMinutes(3);

        internal sealed class Download
        {
            internal readonly Dictionary<long, LocalCoordinate> Nodes = new Dictionary<long, LocalCoordinate>();
            internal readonly Dictionary<long, XElement> Ways = new Dictionary<long, XElement>();
            internal readonly Dictionary<long, XElement> Relations = new Dictionary<long, XElement>();
        }

        internal static async Task<Download?> FetchAsync(ImportRequest request, MapCoordinateContext context,
            ISourceData source, List<string> notes, CancellationToken token)
        {
            var data = new Download();
            var nodes = data.Nodes;
            var ways = data.Ways;
            var relations = data.Relations;
            Uri[] endpoints = OverpassEndpointPool.Resolve(OpenStreetMapTransportProvider.DefaultEndpoint, OpenStreetMapTransportProvider.DefaultEndpoint);
            Uri[] northAmericaEndpoints = endpoints.Take(1).Append(NorthAmericaMirror).Concat(endpoints.Skip(1)).ToArray();
            GeographicEnvelope envelope = context.ProviderQueryEnvelope;
            int across = Math.Max(1, Math.Min(4, (int)Math.Ceiling(request.RealWorldWidthMetres / 8000d)));
            int received = 0;
            var budget = DownloadBudget.ForBusyServers(TimeSpan.FromSeconds(45), request.RoadRetryPause);
            using var downloadDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            downloadDeadline.CancelAfter(DownloadLimit);
            foreach ((double south, double west, double north, double east) in Tiles(envelope, across))
            {
                token.ThrowIfCancellationRequested();
                string bbox = Format(south) + "," + Format(west) + "," + Format(north) + "," + Format(east);
                string landuse = "[\"landuse\"~\"^(" + string.Join("|", BuiltUpUses) + ")$\"]";
                // Fetch enclosing blocks at each tile's centre, even if their boundaries lie beyond the box.
                string query = "[out:xml][timeout:35];is_in(" + Format((south + north) / 2) + ","
                    + Format((west + east) / 2) + ")->.containing;("
                    + "way[\"barrier\"~\"^(fence|hedge)$\"](" + bbox + ");way" + landuse + "(" + bbox + ");"
                    + "relation[\"type\"=\"multipolygon\"]" + landuse + "(" + bbox + ");"
                    + "way(pivot.containing)" + landuse + ";relation(pivot.containing)[\"type\"=\"multipolygon\"]" + landuse + ";);(._;>;);out body;";
                var identity = new ProviderRequestIdentity(Descriptor, "POST", "overpass-bbox/" + bbox, new Dictionary<string, string>
                {
                    { "format", "osm-xml-0.6" }, { "queryContract", Contract }, { "querySha256", StreetTrees.Sha256(query) }
                });
                XElement? root;
                try
                {
                    downloadDeadline.Token.ThrowIfCancellationRequested();
                    // The regional server responds with empty XML outside its extract. Use it only for tiles inside the
                    // contiguous United States' bounding box, well within its North American coverage.
                    bool coveredByMirror = south >= 24d && north <= 50d && west >= -126d && east <= -65d;
                    var fetch = new DownloadRequestSpec(identity, coveredByMirror ? northAmericaEndpoints : endpoints,
                        server => StreetTrees.Post(server, query)) { Budget = budget };
                    SourceResponse response = await source.FetchAsync(fetch, downloadDeadline.Token).ConfigureAwait(false);
                    if (!response.Succeeded) throw new IOException(response.Failure);
                    using Stream stream = response.OpenRead();
                    using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
                    root = XDocument.Load(reader).Root;
                    if (root?.Name != "osm" || root.Element("remark") != null)
                        throw new IOException("OpenStreetMap returned an incomplete answer: " + root?.Element("remark")?.Value);
                    if (response.Note.Length > 0) notes.Add("OpenStreetMap fences and built-up blocks in " + bbox + " used " + response.Note);
                }
                catch (Exception ex) when (ex is IOException || ex is XmlException || (ex is OperationCanceledException && !token.IsCancellationRequested))
                {
                    string reason = downloadDeadline.IsCancellationRequested ? "the fence download ran out of time" : ex.Message;
                    notes.Add(MissingTileNote + bbox + " (south, west, north, east): " + reason);
                    continue;
                }
                received++;
                foreach (XElement element in root.Elements())
                {
                    token.ThrowIfCancellationRequested();
                    switch (element.Name.LocalName)
                    {
                        case "node":
                            var wgs84 = new Wgs84Coordinate((double)element.Attribute("lat")!, (double)element.Attribute("lon")!);
                            Cs2HorizontalCoordinate position = context.RealToCS2(wgs84);
                            nodes[Id(element)] = new LocalCoordinate(position.X, position.Z);
                            break;
                        case "way": ways[Id(element)] = element; break;
                        case "relation": relations[Id(element)] = element; break;
                    }
                }
            }

            return received == 0 ? null : data;
        }

        internal static RoadsPlan? Plan(ImportRequest request, Download data, WaterPlan? water,
            RoadsPlan? roads, PathsPlan? paths, RailPlan? rail, List<ReportEntry> report,
            List<string> notes, CancellationToken token)
        {
            var nodes = data.Nodes;
            var ways = data.Ways;
            var relations = data.Relations;

            var blocks = new List<Block>();
            var unsure = new List<UnsureBlock>();
            bool incomplete = false;
            foreach (var item in ways.Where(w => BuiltUp(w.Value)))
            {
                long[] ring = NodeIds(item.Value);
                if (ReadRing(ring, nodes) is { } outline) blocks.Add(new Block(new[] { outline }, Array.Empty<LocalCoordinate[]>()));
                else Unsure("osm:way:" + item.Key.ToString(CultureInfo.InvariantCulture), ring);
            }

            foreach (var item in relations.Where(r => BuiltUp(r.Value)))
            {
                token.ThrowIfCancellationRequested();
                XElement[] members = item.Value.Elements("member").Where(m => (string?)m.Attribute("type") == "way").ToArray();
                LocalCoordinate[][]? outer = Rings(members.Where(m => (string?)m.Attribute("role") != "inner"), ways, nodes);
                LocalCoordinate[][]? inner = Rings(members.Where(m => (string?)m.Attribute("role") == "inner"), ways, nodes);
                if (outer == null || outer.Length == 0 || inner == null)
                    Unsure("osm:relation:" + item.Key.ToString(CultureInfo.InvariantCulture),
                        members.SelectMany(m => ways.TryGetValue(Ref(m), out XElement? way) ? NodeIds(way) : Array.Empty<long>()));
                else blocks.Add(new Block(outer, inner));
            }

            // A block whose outline cannot be read only rules out fences near its mapped parts. With no mapped
            // part to place it, the block could be anywhere, so every fence is left out as before.
            void Unsure(string sourceId, IEnumerable<long> nodeIds)
            {
                LocalCoordinate[] known = nodeIds.Where(nodes.ContainsKey).Select(id => nodes[id]).ToArray();
                if (known.Length == 0)
                {
                    incomplete = true;
                    notes.Add("Built-up block " + sourceId + " has no mapped outline, so every fence and hedge is left out");
                    return;
                }
                unsure.Add(new UnsureBlock(sourceId, known));
                notes.Add("Built-up block " + sourceId + " has an incomplete mapped outline, so fences and hedges within "
                    + UnsureBlock.MarginMetres.ToString("0", CultureInfo.InvariantCulture) + " m of its mapped parts are left out");
            }

            PathClashes.Grid networks = NetworkOutlines(request.RoadCatalogue, roads, paths, rail);
            var pieces = new List<RoadSubmission>();
            foreach (var item in ways.OrderBy(w => w.Key))
            {
                token.ThrowIfCancellationRequested();
                string? kind = Tag(item.Value, "barrier");
                if (kind != "fence" && kind != "hedge") continue;
                string sourceId = "osm:way:" + item.Key.ToString(CultureInfo.InvariantCulture);
                string feature = (kind == "fence" ? "Fence " : "Hedge ") + sourceId;
                long[] refs = NodeIds(item.Value);
                string? reason = incomplete ? "mapped built-up block geometry is incomplete" : null;
                FencePrefabCapability? type = kind == "fence" ? request.FencePrefab : request.HedgePrefab;
                if (type == null) reason ??= "the game's matching drawable prefab is unavailable";
                if (refs.Length < 2 || refs.Any(id => !nodes.ContainsKey(id))) reason ??= "missing or incomplete mapped line";
                if (reason == null && type != null)
                {
                    var line = refs.Select(id => nodes[id]).ToArray();
                    double half = request.MapSizeMetres / 2 - type.HalfWidth;
                    if (line.Any(p => Math.Abs(p.X) >= half || Math.Abs(p.Z) >= half))
                        reason = "the mapped line reaches outside the playable area";
                    else
                    {
                        for (int i = 1; i < line.Length && reason == null; i++)
                        {
                            LocalCoordinate a = line[i - 1], b = line[i];
                            double length = TransportGeometryMath.Distance(a, b);
                            if (blocks.Any(block => block.Touches(a, b, type.HalfWidth)))
                                reason = "the line touches a mapped built-up block";
                            else if (unsure.FirstOrDefault(block => block.Touches(a, b, type.HalfWidth)) is { } near)
                                reason = "the line is near built-up block " + near.SourceId + ", whose mapped outline is incomplete";
                            else if (length < Math.Max(0.01, type.MinimumLength)) reason = "a mapped section is shorter than the game's minimum";
                            else if (Along(a, b, length, p => water?.IsWaterAt(p.X, p.Z) == true))
                                reason = "the mapped line crosses planned water";
                            else if (Along(a, b, length, p => networks.Touches(p, type.HalfWidth + 1, null)))
                                reason = "the mapped line crosses a planned road, path or track";
                        }
                        if (reason == null)
                        {
                            for (int i = 1; i < line.Length; i++)
                            {
                                LocalCoordinate a = line[i - 1], b = line[i];
                                string piece = sourceId + ":" + i.ToString(CultureInfo.InvariantCulture);
                                string from = "fence:node:" + refs[i - 1].ToString(CultureInfo.InvariantCulture);
                                string to = "fence:node:" + refs[i].ToString(CultureInfo.InvariantCulture);
                                pieces.Add(new RoadSubmission(feature, sourceId, piece, type.PrefabId, from, to,
                                    At(a, b, 0), At(a, b, 1d / 3), At(a, b, 2d / 3), At(a, b, 1)));
                            }
                        }
                    }
                }
                report.Add(new ReportEntry(reason == null ? Outcome.Built : Outcome.Skipped, feature, reason ?? string.Empty));
            }
            return new RoadsPlan(pieces);
        }

        private static IEnumerable<(double South, double West, double North, double East)> Tiles(GeographicEnvelope envelope, int across)
        {
            double height = (envelope.NorthDegrees - envelope.SouthDegrees) / across;
            double longitudeSpan = envelope.LongitudeIntervals.Sum(interval => interval.EastDegrees - interval.WestDegrees);
            foreach (LongitudeInterval interval in envelope.LongitudeIntervals)
            {
                double span = interval.EastDegrees - interval.WestDegrees;
                int columns = longitudeSpan > 0 ? Math.Max(1, (int)Math.Ceiling(across * span / longitudeSpan)) : 1;
                double width = span / columns;
                for (int row = 0; row < across; row++)
                    for (int column = 0; column < columns; column++)
                        yield return (envelope.SouthDegrees + row * height, interval.WestDegrees + column * width,
                            row == across - 1 ? envelope.NorthDegrees : envelope.SouthDegrees + (row + 1) * height,
                            column == columns - 1 ? interval.EastDegrees : interval.WestDegrees + (column + 1) * width);
            }
        }

        private static PathClashes.Grid NetworkOutlines(RoadCatalogue? catalogue, RoadsPlan? roads, PathsPlan? paths, RailPlan? rail)
        {
            var outlines = new PathClashes.Grid();
            if (catalogue == null) return outlines;
            var roadsWidth = catalogue.Types.ToDictionary(t => t.PrefabId, t => t.WidthMeters, StringComparer.Ordinal);
            var railWidth = catalogue.Tracks.ToDictionary(t => t.PrefabId, t => t.WidthMeters, StringComparer.Ordinal);
            Add(roads, s => roadsWidth.TryGetValue(s.PrefabId, out double width) ? width : 16);
            Add(paths?.Network, s => PathsLayer.WidthOf(s, catalogue));
            Add(rail?.Tracks, s => railWidth.TryGetValue(s.PrefabId, out double width) ? width : 12);
            return outlines;

            void Add(RoadsPlan? network, Func<RoadSubmission, double> width)
            {
                if (network == null) return;
                foreach (RoadSubmission s in network.Submissions.Where(s => s.Level == 0))
                    outlines.Add(s, width(s) / 2);
            }
        }

        private static bool Along(LocalCoordinate a, LocalCoordinate b, double length, Func<RoadPoint, bool> touches)
        {
            int steps = Math.Max(1, (int)Math.Ceiling(length / 2));
            for (int i = 0; i <= steps; i++)
            {
                RoadPoint p = At(a, b, i / (double)steps);
                if (touches(p)) return true;
            }
            return false;
        }

        private static string Format(double degrees) => degrees.ToString("F7", CultureInfo.InvariantCulture);
        private static long Id(XElement element) => (long)element.Attribute("id")!;
        private static long Ref(XElement element) => (long)element.Attribute("ref")!;
        private static long[] NodeIds(XElement way) => way.Elements("nd").Select(Ref).ToArray();
        private static string? Tag(XElement element, string key) =>
            (string?)element.Elements("tag").FirstOrDefault(t => (string?)t.Attribute("k") == key)?.Attribute("v");
        private static bool BuiltUp(XElement element) => BuiltUpUses.Contains(Tag(element, "landuse"));
        private static RoadPoint At(LocalCoordinate a, LocalCoordinate b, double t) => new RoadPoint(a.X + (b.X - a.X) * t, a.Z + (b.Z - a.Z) * t);

        private static LocalCoordinate[]? ReadRing(IReadOnlyList<long> ring, Dictionary<long, LocalCoordinate> nodes) =>
            ring.Count >= 4 && ring[0] == ring[ring.Count - 1] && ring.All(nodes.ContainsKey) ? ring.Select(id => nodes[id]).ToArray() : null;

        private static LocalCoordinate[][]? Rings(IEnumerable<XElement> members, Dictionary<long, XElement> ways, Dictionary<long, LocalCoordinate> nodes)
        {
            var pending = new List<long[]>();
            foreach (XElement member in members)
            {
                if (!ways.TryGetValue(Ref(member), out XElement? way)) return null;
                long[] ids = NodeIds(way);
                if (ids.Length < 2) return null;
                pending.Add(ids);
            }
            var rings = new List<LocalCoordinate[]>();
            while (pending.Count > 0)
            {
                var ring = pending[0].ToList();
                pending.RemoveAt(0);
                while (ring[ring.Count - 1] != ring[0])
                {
                    long end = ring[ring.Count - 1];
                    int join = pending.FindIndex(ids => ids[0] == end || ids[ids.Length - 1] == end);
                    if (join < 0) return null;
                    long[] next = pending[join];
                    pending.RemoveAt(join);
                    ring.AddRange(next[0] == end ? next.Skip(1) : next.Reverse().Skip(1));
                }
                if (ReadRing(ring, nodes) is not { } outline) return null;
                rings.Add(outline);
            }
            return rings.ToArray();
        }

        /// <summary>The box around the mapped parts of a built-up block whose outline cannot be read, widened by a margin.</summary>
        private sealed class UnsureBlock
        {
            public const double MarginMetres = 100d;
            private readonly double _west, _east, _south, _north;

            public UnsureBlock(string sourceId, IReadOnlyCollection<LocalCoordinate> known)
            {
                SourceId = sourceId;
                _west = known.Min(p => p.X) - MarginMetres; _east = known.Max(p => p.X) + MarginMetres;
                _south = known.Min(p => p.Z) - MarginMetres; _north = known.Max(p => p.Z) + MarginMetres;
            }

            public string SourceId { get; }

            public bool Touches(LocalCoordinate a, LocalCoordinate b, double halfWidth) =>
                Math.Max(a.X, b.X) + halfWidth >= _west && Math.Min(a.X, b.X) - halfWidth <= _east
                && Math.Max(a.Z, b.Z) + halfWidth >= _south && Math.Min(a.Z, b.Z) - halfWidth <= _north;
        }

        private sealed class Block
        {
            private readonly LocalCoordinate[][] _outer, _inner;
            private readonly double _west, _east, _south, _north;

            public Block(LocalCoordinate[][] outer, LocalCoordinate[][] inner)
            {
                _outer = outer;
                _inner = inner;
                LocalCoordinate[] points = outer.SelectMany(ring => ring).ToArray();
                _west = points.Min(p => p.X); _east = points.Max(p => p.X);
                _south = points.Min(p => p.Z); _north = points.Max(p => p.Z);
            }

            public bool Touches(LocalCoordinate a, LocalCoordinate b, double halfWidth)
            {
                if (Math.Max(a.X, b.X) + halfWidth < _west || Math.Min(a.X, b.X) - halfWidth > _east
                    || Math.Max(a.Z, b.Z) + halfWidth < _south || Math.Min(a.Z, b.Z) - halfWidth > _north) return false;
                foreach (LocalCoordinate[] ring in _outer.Concat(_inner))
                    for (int i = 1; i < ring.Length; i++)
                    {
                        LocalCoordinate c = ring[i - 1], d = ring[i];
                        if (TransportGeometryMath.SegmentsIntersect(a, b, c, d)
                            || TransportGeometryMath.PointSegmentDistance(a, c, d) <= halfWidth
                            || TransportGeometryMath.PointSegmentDistance(b, c, d) <= halfWidth
                            || TransportGeometryMath.PointSegmentDistance(c, a, b) <= halfWidth
                            || TransportGeometryMath.PointSegmentDistance(d, a, b) <= halfWidth) return true;
                    }
                // Once boundary contact is ruled out, the whole segment is on the same side as its start.
                return _outer.Count(ring => Inside(a, ring)) > _inner.Count(ring => Inside(a, ring));
            }

            private static bool Inside(LocalCoordinate p, LocalCoordinate[] ring)
            {
                bool inside = false;
                for (int i = 1; i < ring.Length; i++)
                {
                    LocalCoordinate a = ring[i - 1], b = ring[i];
                    if ((a.Z > p.Z) != (b.Z > p.Z) && p.X < a.X + (b.X - a.X) * (p.Z - a.Z) / (b.Z - a.Z))
                        inside = !inside;
                }
                return inside;
            }
        }
    }
}
