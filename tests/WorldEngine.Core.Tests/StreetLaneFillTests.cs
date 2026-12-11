using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    internal static class StreetLaneFillTests
    {
        private const string FillReason = "lanes from the rest of the street";

        public static async Task<int> Run()
        {
            int checks = await UntaggedBlockKeepsTheStreetWidth();
            checks += await ABlockKeepsItsMappedLaneCount();
            checks += await LanesStayWithinTheConnectedNamedClass();
            checks += await ABlockDoesNotTransferInferredLanesAcrossClasses();
            checks += await MotorwayKeepsItsOwnLanePolicy();
            checks += await SanFranciscoCaliforniaStreet();
            Console.WriteLine("Street lane fill tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> UntaggedBlockKeepsTheStreetWidth()
        {
            var named = new[] { ("highway", "primary"), ("name", "Broadway") };
            var wide = named.Append(("lanes", "6")).ToArray();
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -650, 0).Node(2, -400, 0).Node(3, 400, 0).Node(4, 650, 0)
                .Way(10, wide, 1, 2)
                .Way(20, named, 2, 3)
                .Way(30, wide, 3, 4);

            (RoadsPlan? roads, LayerReport report) = await osm.PlanAsync();
            Check(roads!.Submissions.Count > 0 && roads.Submissions.All(s => s.PrefabId == "RoadPrefab:Large Road"),
                "the whole street block keeps the mapped six-lane width");
            Check(report.Entries.Any(e => e.Feature == "road osm:way:20 Broadway (primary)"
                && e.Outcome == Outcome.Approximated && e.Reason.Contains(FillReason)),
                "the untagged way is reported as approximated from its street");
            return 2;
        }

        private static async Task<int> ABlockKeepsItsMappedLaneCount()
        {
            var named = new[] { ("highway", "primary"), ("name", "Broadway") };
            var wide = named.Append(("lanes", "6")).ToArray();
            var narrower = named.Append(("lanes", "4")).ToArray();
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -750, 0).Node(2, -470, 0).Node(3, -230, 0)
                .Node(4, 380, 0).Node(5, 630, 0).Node(6, -230, -400)
                .Way(10, wide, 1, 2)
                .Way(11, wide, 2, 3)
                .Way(20, named, 3, 4)
                .Way(30, narrower, 4, 5)
                .Way(40, new[] { ("highway", "primary"), ("name", "Side Street") }, 3, 6);

            (RoadsPlan? roads, LayerReport report) = await osm.PlanAsync();
            var east = roads!.Submissions.Where(s => s.Start.X > -231 && s.End.X > 0).ToArray();
            Check(east.Length > 0 && east.All(s => s.PrefabId == "RoadPrefab:Medium Road"),
                "a particular block keeps its own mapped four lanes even though six is more common on the connected street");
            Check(report.Entries.All(e => !e.Feature.StartsWith("road osm:way:30 ", StringComparison.Ordinal) || !e.Reason.Contains(FillReason)),
                "a mapped count is never attributed to lane filling");
            return 2;
        }

        private static async Task<int> LanesStayWithinTheConnectedNamedClass()
        {
            var named = new[] { ("highway", "primary"), ("name", "Broadway") };
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -550, 0).Node(2, 0, 0).Node(3, 540, 0).Node(4, 0, -500).Node(5, 0, 480)
                .Node(6, -550, -700).Node(7, 540, -700)
                .Way(10, named.Append(("lanes", "6")).ToArray(), 1, 2)
                .Way(20, named, 2, 3)
                .Way(30, new[] { ("highway", "primary"), ("name", "Side Street") }, 2, 4)
                .Way(40, new[] { ("highway", "secondary"), ("name", "Broadway") }, 2, 5)
                .Way(50, named, 6, 7);

            (RoadsPlan? roads, LayerReport report) = await osm.PlanAsync();
            Check(UsesPrefab(roads!, "osm:way:20", "RoadPrefab:Large Road"), "the connected part of Broadway gains six lanes");
            Check(UsesPrefab(roads!, "osm:way:30", "RoadPrefab:Medium Road"), "the differently named side street keeps its four-lane default");
            Check(UsesPrefab(roads!, "osm:way:40", "RoadPrefab:Small Road"), "the same-name secondary street keeps its two-lane default");
            Check(UsesPrefab(roads!, "osm:way:50", "RoadPrefab:Medium Road"), "a separate street with the same name keeps its four-lane default");
            Check(report.Entries.Count(e => e.Reason.Contains(FillReason)) == 1, "only the connected same-class way has an inferred lane count");
            return 5;
        }

        private static async Task<int> ABlockDoesNotTransferInferredLanesAcrossClasses()
        {
            var named = new[] { ("highway", "primary"), ("name", "Broadway") };
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -750, 0).Node(2, -500, 0).Node(3, 240, 0).Node(4, 700, 0)
                .Way(10, named.Append(("lanes", "6")).ToArray(), 1, 2)
                .Way(20, named, 2, 3)
                .Way(30, new[] { ("highway", "secondary"), ("name", "Broadway") }, 3, 4);

            (RoadsPlan? roads, _) = await osm.PlanAsync();
            Check(UsesPrefab(roads!, "osm:way:30", "RoadPrefab:Small Road"),
                "the untagged secondary way keeps two lanes where Broadway changes class");
            return 1;
        }

        private static async Task<int> MotorwayKeepsItsOwnLanePolicy()
        {
            var named = new[] { ("highway", "motorway"), ("name", "Eastern Expressway"), ("oneway", "yes") };
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -650, 0).Node(2, 0, 0).Node(3, 650, 0)
                .Way(10, named.Append(("lanes", "4")).ToArray(), 1, 2)
                .Way(20, named, 2, 3);

            (RoadsPlan? roads, LayerReport report) = await osm.PlanAsync();
            Check(roads!.Submissions.Any(piece => piece.SourceId == "osm:way:20")
                && report.Entries.Any(entry => entry.Feature.StartsWith("road osm:way:20 ", StringComparison.Ordinal)
                    && entry.Outcome != Outcome.Skipped && !entry.Reason.Contains(FillReason)),
                "an untagged motorway stays connected under the highway lane policy");
            return 1;
        }

        private static async Task<int> SanFranciscoCaliforniaStreet()
        {
            TestPlace place = TestPlaces.SanFrancisco;
            string suite = TestPlaces.SuiteName(place);
            string folder = TestPlaces.RecordingFolder(place);
            if (!Directory.Exists(Path.Combine(folder, "requests"))) return PlaceSuites.Skip(suite, place);

            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Roundabouts },
                place.MapSizeMetres, scale: 1d, smoothing: Smoothing.Light)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                DetailLevel = DetailLevel.Everything,
                ForceRoadSource = RoadSource.OpenStreetMap,
                RoadRetryPause = TimeSpan.Zero
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, new RecordedSourceData(folder, allowSameArea: true), null, CancellationToken.None);
            if (result.Plan.Roads is not RoadsPlan roads || roads.SourceDataset == null)
                return PlaceSuites.Skip(suite, place, "OpenStreetMap transport recording");

            const string way = "osm:way:254466686";
            Check(UsesPrefab(roads, way, "RoadPrefab:Medium Road"), "the recorded untagged California Street way gets four lanes, the mapped count on the street");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(report.Entries.Any(e => e.Feature == "road " + way + " California Street (tertiary)"
                && e.Outcome == Outcome.Approximated && e.Reason.Contains(FillReason)),
                "the Import report identifies the inferred California Street lanes");
            Console.WriteLine("San Francisco California Street " + way + ": four lanes, Approximated (" + FillReason + ")");
            const string jessie = "osm:way:32954112";
            const string mission = "osm:way:771701157";
            const string junction = "osm:node:371151391:family:road";
            var mapped = roads.SourceContext!.LocalToCS2(roads.SourceGraph!.GetNode(junction).Coordinate);
            RoadPoint[] jessieEnds = roads.Submissions.Where(s => s.SourceId == jessie)
                .SelectMany(s => new[] { (s.StartEndpoint, s.Start), (s.EndEndpoint, s.End) })
                .Where(end => end.Item1 == junction).Select(end => end.Item2).ToArray();
            Console.WriteLine($"Jessie West junction: {string.Join(", ", jessieEnds.Select(end => StreetScores.Distance(end, new RoadPoint(mapped.X, mapped.Z))))} m from its source position");
            Check(jessieEnds.Length > 0 && jessieEnds.All(end => StreetScores.Distance(end, new RoadPoint(mapped.X, mapped.Z)) <= StreetScores.MaximumEndMove),
                "inferred Mission Street lanes preserve the Jessie West Street junction within its movement limit");
            Check(roads.Submissions.Any(s => s.SourceId == mission && (s.StartEndpoint == junction || s.EndEndpoint == junction)),
                "the short Mission Street piece still connects to Jessie West Street");
            return PlaceSuites.Ran(suite, 4);
        }

        private static bool UsesPrefab(RoadsPlan roads, string sourceId, string prefab)
        {
            var pieces = roads.Submissions.Where(s => s.SourceId == sourceId).ToArray();
            return pieces.Length > 0 && pieces.All(s => s.PrefabId == prefab);
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception("Check failed: " + message);
        }
    }
}
