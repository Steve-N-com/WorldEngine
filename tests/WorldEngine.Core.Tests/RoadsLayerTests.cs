using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The Roads Layer through the plan seam: an Import request with the Roads Layer and the road
    /// catalogue in, road submissions and the Roads report out.
    /// </summary>
    internal static class RoadsLayerTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await FailedRoadDownloadLeavesAnEmptyLayerWithAReportEntry();
            checks += await TrafficSideKeepsMappedDirections();
            checks += await BridgesAreRaisedAndTunnelsLowered();
            checks += await DavisMainRoads();
            Console.WriteLine("Roads Layer tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> TrafficSideKeepsMappedDirections()
        {
            RoadCatalogue catalogue = FixtureCatalogue();
            var types = catalogue.Types.ToDictionary(t => t.PrefabId);
            async Task<RoadsPlan> Plan(bool left)
            {
                var osm = new RoadsCleanupTests.SyntheticOsm()
                    .Node(1, -200, 0).Node(2, 200, 0)
                    .Node(3, -200, 150).Node(4, 200, 150)
                    .Node(5, -200, -150).Node(6, 200, -150)
                    .Way(10, new[] { ("highway", "secondary"), ("lanes", "2") }, 1, 2)
                    .Way(20, new[] { ("highway", "secondary"), ("oneway", "yes") }, 3, 4)
                    .Way(30, new[] { ("highway", "secondary"), ("oneway", "-1") }, 5, 6);
                var request = new ImportRequest(45, 7, new[] { Layer.Roads }, 2000)
                {
                    RoadCatalogue = catalogue, LeftHandTraffic = left
                };
                return (await ImportPlanner.PlanAsync(request, osm, null, CancellationToken.None)).Plan.Roads!;
            }

            RoadsPlan right = await Plan(false), left = await Plan(true);
            Check(left.LeftHandTraffic && !right.LeftHandTraffic, "the road plan carries the requested traffic side");
            foreach (RoadsPlan plan in new[] { left, right })
            {
                var byWay = plan.Submissions.ToLookup(s => s.SourceId);
                Check(byWay["osm:way:10"].Any() && byWay["osm:way:10"].All(s =>
                    types[s.PrefabId].ForwardLanes == 1 && types[s.PrefabId].BackwardLanes == 1), "two lanes, one each way");
                Check(byWay["osm:way:20"].Any() && byWay["osm:way:20"].All(s =>
                    types[s.PrefabId].OneWay && s.Start.X < s.End.X), "oneway=yes still goes east");
                Check(byWay["osm:way:30"].Any() && byWay["osm:way:30"].All(s =>
                    types[s.PrefabId].OneWay && s.Start.X > s.End.X), "oneway=-1 still goes west");
            }
            return 7;
        }

        private static async Task<int> FailedRoadDownloadLeavesAnEmptyLayerWithAReportEntry()
        {
            ImportResult result = await ImportPlanner.PlanAsync(RoadsRequest(TestPlaces.Davis), new UnreachableSourceData(), null, CancellationToken.None);

            Check(result.Plan.Roads == null, "a failed road download leaves the Roads Layer empty");
            LayerReport roads = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(roads.Built == 0 && roads.Skipped == 1, "the Roads Layer is reported as skipped");
            Check(roads.Entries.Single().Reason.IndexOf("download", StringComparison.OrdinalIgnoreCase) >= 0,
                "the skip reason names the failed download: " + roads.Entries.Single().Reason);
            return 3;
        }

        /// <summary>
        /// Bridges (ticket #55) are built raised over the roads they cross, which they share no
        /// node with. Tunnels and roads on a lower layer (ticket #56) are built lowered under the
        /// ground and the roads above them, on level -1, instead of at ground level, where the game
        /// would join them at grade to every road they cross. The roads above them stay.
        /// (Changed deliberately by #55: way 11, the bridge, used to be skipped as well; changed
        /// deliberately by #56: ways 30 and 40 used to be skipped until the tunnels came.)
        /// </summary>
        private static async Task<int> BridgesAreRaisedAndTunnelsLowered()
        {
            // An east-west primary road with a bridge in the middle (nodes 2-3) passing over a
            // north-south street; a tunnel and an unmarked layer=-1 underpass further north;
            // a road tagged bridge=no and layer=0 is an ordinary road.
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -400, 0).Node(2, -100, 0).Node(3, 100, 0).Node(4, 400, 0)
                .Node(5, 0, -400).Node(6, 0, 400)
                .Node(7, -400, 200).Node(8, 400, 200)
                .Node(9, -400, -200).Node(10, 400, -200)
                .Node(11, -400, 300).Node(12, 400, 300)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("bridge", "yes"), ("layer", "1") }, 2, 3)
                .Way(12, "primary", 3, 4)
                .Way(20, "primary", 5, 6)
                .Way(30, new[] { ("highway", "primary"), ("tunnel", "yes"), ("layer", "-1") }, 7, 8)
                .Way(40, new[] { ("highway", "primary"), ("layer", "-1") }, 9, 10)
                .Way(50, new[] { ("highway", "primary"), ("bridge", "no"), ("layer", "0") }, 11, 12);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned");

            foreach (long id in new long[] { 30, 40 })
            {
                RoadSubmission[] lowered = plan!.Submissions.Where(s => s.SourceId == "osm:way:" + id).ToArray();
                Check(lowered.Length > 0 && lowered.All(s => s.Level == -1 && s.StartElevationMetres <= 0 && s.EndElevationMetres <= 0),
                    "way " + id + " is handed to the game lowered on level -1");
                ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:" + id + " ", StringComparison.Ordinal));
                Check(entry.Outcome == Outcome.Built, "way " + id + " is reported built: " + entry.Outcome + " " + entry.Reason);
            }
            Check(plan!.TunnelsPlanned == 2 && plan.TunnelsSkipped == 0, "two tunnels are planned: " + plan.TunnelsPlanned + " planned, " + plan.TunnelsSkipped + " skipped");
            foreach (long id in new long[] { 10, 11, 12, 20, 50 })
                Check(plan!.Submissions.Any(s => s.SourceId == "osm:way:" + id), "way " + id + " is still built");
            // The bridge is raised over the street, with the clearance where it crosses it.
            RoadSubmission[] bridge = plan!.Submissions.Where(s => s.SourceId == "osm:way:11").ToArray();
            RoadCrossing[] over = bridge.SelectMany(s => s.Crossings).Where(c => c.BeneathFeature.StartsWith("road osm:way:20 ", StringComparison.Ordinal)).ToArray();
            Check(bridge.All(s => s.Level == 1) && over.Length == 1 && over[0].ClearanceMetres >= Bridges.RoadClearanceMetres - 0.01,
                "the bridge crosses the street once, " + Bridges.RoadClearanceMetres + " m above it: " + string.Join(", ", over.Select(c => c.ClearanceMetres.ToString("0.0", CultureInfo.InvariantCulture))));
            Check(plan.BridgesPlanned == 1 && plan.BridgesSkipped == 0, "one bridge is planned: " + plan.BridgesPlanned + " planned, " + plan.BridgesSkipped + " skipped");
            // The street under the bridge is not split where the bridge crosses it.
            // (It is 800 m long, so it is cut into pieces of at most 200 m, the game's longest edge;
            // none of their ends is a junction with another road.)
            var street = plan!.Submissions.Where(s => s.SourceId == "osm:way:20").ToArray();
            var others = new HashSet<string>(plan.Submissions.Where(s => s.SourceId != "osm:way:20").SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }));
            Check(street.Length == 4 && street.All(s => !others.Contains(s.StartEndpoint) && !others.Contains(s.EndEndpoint)), "the street under the bridge joins no other road");
            return 12;
        }

        private static async Task<int> DavisMainRoads()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Davis);
            OsmMainRoads? osm = recorded == null ? null : await OsmMainRoads.ReadAsync(TestPlaces.Davis, recorded);
            if (recorded == null) return 0;
            if (osm == null) return PlaceSuites.Skip(TestPlaces.SuiteName(TestPlaces.Davis), TestPlaces.Davis, "road recording");

            var timer = Stopwatch.StartNew();
            ImportResult result = await ImportPlanner.PlanAsync(RoadsRequest(TestPlaces.Davis), recorded, null, CancellationToken.None);
            timer.Stop();
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("Davis roads were not planned: " + string.Join("; ", report.Entries.Select(e => e.Feature + ": " + e.Reason)));
            int checks = 0;
            Console.WriteLine("Davis main roads: " + plan.Submissions.Count + " submissions planned in " + timer.Elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture)
                + " s; report " + report.Built + " built, " + report.Approximated + " approximated, " + report.Skipped + " skipped");

            Check(timer.Elapsed.TotalSeconds < 5, "planning Davis main roads takes a few seconds at most (" + timer.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");
            checks++;

            // Every main road with a node on the map is in the report, as planned, approximated or skipped.
            string[] features = report.Entries.Select(e => e.Feature).ToArray();
            long[] missing = osm.Ways.Where(w => w.NodesOnMap > 0 && !features.Any(f => f.StartsWith("road osm:way:" + w.Id.ToString(CultureInfo.InvariantCulture) + " ", StringComparison.Ordinal))).Select(w => w.Id).ToArray();
            Check(missing.Length == 0, "every main road on the map is in the report; missing: " + string.Join(", ", missing.Take(10)));
            Check(report.Built > 100, "Davis has well over a hundred main roads planned (" + report.Built + ")");
            checks += 2;

            // Tunnels and roads on a lower layer: handed to the game lowered (level below 0), or
            // left out with their reason; never at ground level. (Changed deliberately by #56: they
            // used to be skipped until the tunnels came; see TunnelsTests.)
            OsmWay[] grade = osm.Ways.Where(w => w.GradeSeparated && w.NodesOnMap > 0).ToArray();
            foreach (OsmWay way in grade)
            {
                string id = "osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture);
                Check(plan.Submissions.Where(s => s.SourceId == id).All(s => s.Level < 0), "tunnel " + way.Id + " is not handed to the game at ground level");
                Check(report.Entries.Any(e => e.Feature.StartsWith("road " + id + " ", StringComparison.Ordinal) && (e.Outcome == Outcome.Built || e.Reason.Length > 0)),
                    "tunnel " + way.Id + " is in the report, with its reason if not simply built");
            }
            Check(grade.Length > 0, "Davis has main-road tunnels or underpasses on the map (" + grade.Length + ")");
            checks += 3;

            // A main road inside the map is split at its junctions. A generalised block can span
            // several source ways and be recorded under its leading way, so the per-way count only
            // applies to roads outside such blocks.
            var piecesByWay = plan.Submissions.GroupBy(s => s.SourceId).ToDictionary(g => g.Key, g => g.Select(s => s.PieceId).Distinct().Count());
            var streetBlocks = new HashSet<string>(plan.Submissions.Where(SurfaceStreets.IsBlock).Select(s => s.SourceId));
            // (A bridge or tunnel left out as too steep also leaves pieces out, #55, #56.)
            var cleanedUp = new HashSet<string>(report.Entries.Where(e => e.Reason.Contains("piece") || e.Reason.Contains("the bridge was not built") || e.Reason.Contains("the tunnel was not built")).Select(e => e.Feature.Split(' ')[1]));
            int compared = 0;
            foreach (OsmWay way in osm.Ways.Where(w => w.InsideMap))
            {
                string id = "osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture);
                if (streetBlocks.Contains(id) || !piecesByWay.TryGetValue(id, out int pieces)) continue;
                int expected = osm.ExpectedPieces(way);
                Check(cleanedUp.Contains(id) ? pieces <= expected : pieces == expected, "way " + way.Id + " is split at its " + (expected - 1) + " junctions into " + expected + " pieces, not " + pieces);
                compared++;
            }
            Check(compared > 100, "the split was compared on more than a hundred roads (" + compared + ")");
            checks += 2;

            // Junctions: where source roads share a node, every road end there is one endpoint.
            var ends = plan.Submissions.SelectMany(s => new[] { (Id: s.StartEndpoint, Point: s.Start), (Id: s.EndEndpoint, Point: s.End) }).ToArray();
            var endsByCell = ends.ToLookup(e => Cell(e.Point));
            int junctions = 0;
            foreach (OsmNode node in osm.JunctionNodes)
            {
                var here = Near(endsByCell, node.Position, 0.01).ToArray();
                if (here.Length == 0) continue; // every road at this node was skipped
                Check(here.Select(e => e.Id).Distinct().Count() == 1, "the roads meeting at OSM node " + node.Id + " share one endpoint: " + string.Join(", ", here.Select(e => e.Id).Distinct()));
                // A piece too short for CS2 is left out, which can leave a single road end here.
                bool pieceLeftOut = osm.Ways.Any(w => w.NodeIds.Contains(node.Id) && cleanedUp.Contains("osm:way:" + w.Id.ToString(CultureInfo.InvariantCulture)));
                Check(here.Length >= 2 || pieceLeftOut, "OSM node " + node.Id + " joins at least two road ends, not " + here.Length);
                junctions++;
            }
            Check(junctions > 100, "more than a hundred junctions were checked (" + junctions + ")");
            foreach (var group in ends.GroupBy(e => e.Id))
                Check(group.Select(e => e.Point).Distinct().Count() == 1, "endpoint " + group.Key + " has one exact position");
            checks += 3;

            // One-way roads keep their direction: each submission runs forward along the source way
            // (backward for oneway=-1).
            int oneWays = 0;
            var submissionsByWay = plan.Submissions.ToLookup(s => s.SourceId);
            foreach (OsmWay way in osm.Ways.Where(w => w.InsideMap && w.OneWay != 0 && !w.Closed))
            {
                foreach (RoadSubmission s in submissionsByWay["osm:way:" + way.Id.ToString(CultureInfo.InvariantCulture)])
                {
                    // A merged junction may move an end next to another vertex: then only no reversal is required.
                    double from = way.PositionAlong(s.Start), to = way.PositionAlong(s.End);
                    bool moved = cleanedUp.Contains(s.SourceId);
                    Check(way.OneWay > 0 ? (moved ? from <= to : from < to) : (moved ? from >= to : from > to), "one-way road " + way.Id + " keeps its direction (" + from.ToString("0.0", CultureInfo.InvariantCulture) + " m to " + to.ToString("0.0", CultureInfo.InvariantCulture) + " m along it)");
                    oneWays++;
                }
            }
            Check(oneWays > 50, "more than fifty one-way submissions were checked (" + oneWays + ")");
            checks += 2;

            // A road the game refuses ends up skipped with the game's reason; one partly refused is approximated.
            RoadSubmission[] whole = plan.Submissions.GroupBy(s => s.Feature).First(g => g.Count() >= 2).ToArray();
            ImportReport refused = result.Report.WithRoadsRefused(plan, whole.Select(s => new RoadRefusal(s, "TightCurve")));
            ReportEntry entry = refused.Layers.Single(l => l.Layer == Layer.Roads).Entries.Single(e => e.Feature == whole[0].Feature);
            Check(entry.Outcome == Outcome.Skipped && entry.Reason.Contains("TightCurve"), "a road the game refused is skipped with the game's reason: " + entry.Reason);
            ImportReport partly = result.Report.WithRoadsRefused(plan, new[] { new RoadRefusal(whole[0], "OverlapExisting") });
            entry = partly.Layers.Single(l => l.Layer == Layer.Roads).Entries.Single(e => e.Feature == whole[0].Feature);
            Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains("OverlapExisting"), "a road the game refused in part is approximated with the reason: " + entry.Reason);
            checks += 2;
            return checks;
        }

        private static (long, long) Cell(RoadPoint p) => ((long)Math.Floor(p.X), (long)Math.Floor(p.Z));

        private static IEnumerable<(string Id, RoadPoint Point)> Near(ILookup<(long, long), (string Id, RoadPoint Point)> cells, RoadPoint p, double radius)
        {
            (long cx, long cz) = Cell(p);
            for (long dx = -1; dx <= 1; dx++)
                for (long dz = -1; dz <= 1; dz++)
                    foreach (var e in cells[(cx + dx, cz + dz)])
                        if (Math.Abs(e.Point.X - p.X) <= radius && Math.Abs(e.Point.Z - p.Z) <= radius) yield return e;
        }

        internal static ImportRequest RoadsRequest(TestPlace place) =>
            new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads }, place.MapSizeMetres)
            {
                RoadCatalogue = FixtureCatalogue(),
                DetailLevel = DetailLevel.MainRoads,
                RoadRetryPause = TimeSpan.Zero
            };

        internal static RoadCatalogue FixtureCatalogue() =>
            RoadCatalogue.Load(System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "road-catalogue.txt"));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        private sealed class UnreachableSourceData : ISourceData
        {
            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token) =>
                Task.FromResult(SourceResponse.Failed(null, "network unreachable"));
        }
    }
}
