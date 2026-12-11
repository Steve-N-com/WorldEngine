using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Realism;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    internal static class AsymmetricStreetsTests
    {
        public static async Task<int> Run()
        {
            const string asymmetric = "RoadPrefab:Small Road Asymmetric";
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -400, 0).Node(2, 400, 0)
                .Node(3, -400, 200).Node(4, 400, 200)
                .Way(10, Tags("2", "1"), 1, 2)
                .Way(20, Tags("1", "2"), 3, 4);

            (RoadsPlan? roads, _) = await osm.PlanAsync();
            var forward = roads!.Submissions.Where(s => s.SourceId == "osm:way:10").ToArray();
            var backward = roads.Submissions.Where(s => s.SourceId == "osm:way:20").ToArray();
            Check(forward.Length > 0 && forward.All(s => s.PrefabId == asymmetric && s.Start.X < s.End.X),
                "a mapped 2+1 street picks the exact type with its two lanes going forward");
            Check(backward.Length > 0 && backward.All(s => s.PrefabId == asymmetric && s.Start.X > s.End.X),
                "a mapped 1+2 street picks the exact type with its two lanes going backward");
            var retries = roads.AlternativesFor(forward.Concat(backward));
            Check(retries.Next().All(a => a.Course.PrefabId == asymmetric),
                "shape recovery offers no narrower prefab that loses a mapped lane");
            int checks = 3 + await ABlockKeepsTheLaneCapacityOfEveryMappedWay();
            checks += await ExactTypeAndFallback();
            checks += await SanFranciscoAsymmetricStreets();
            Console.WriteLine("Asymmetric streets tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> ABlockKeepsTheLaneCapacityOfEveryMappedWay()
        {
            const string symmetric = "RoadPrefab:Medium Road";
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -400, 0).Node(2, 200, 0).Node(3, 400, 0)
                .Way(10, new[] { ("name", "Broadway") }.Concat(Tags("2", "1")).ToArray(), 1, 2)
                .Way(20, new[] { ("name", "Broadway"), ("highway", "primary"), ("lanes", "3"), ("lanes:forward", "1"),
                    ("lanes:both_ways", "0") }, 2, 3);

            (RoadsPlan? roads, _) = await osm.PlanAsync();
            Check(roads!.Submissions.Count > 0 && roads.Submissions.All(s => s.PrefabId == symmetric),
                "a block keeps the symmetric type when the mapped total and one direction require more lanes in the other direction");
            return 1;
        }

        private static async Task<int> SanFranciscoAsymmetricStreets()
        {
            TestPlace place = TestPlaces.SanFrancisco;
            string suite = TestPlaces.SuiteName(place);
            string folder = TestPlaces.RecordingFolder(place);
            if (!Directory.Exists(Path.Combine(folder, "requests"))) return PlaceSuites.Skip(suite, place);
            var recorded = new RecordedSourceData(folder, allowSameArea: true);

            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Paths, Layer.Roundabouts, Layer.OutsideConnections },
                place.MapSizeMetres, scale: 1d, smoothing: Smoothing.Light)
            {
                DetailLevel = DetailLevel.Everything,
                ForceRoadSource = RoadSource.OpenStreetMap,
                RoadCatalogue = catalogue,
                RoadRetryPause = TimeSpan.Zero
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            if (result.Plan.Roads is not RoadsPlan roads || roads.SourceDataset is not { } ways)
                return PlaceSuites.Skip(suite, place, "OpenStreetMap transport recording");
            var mapped = ways.Ways.Where(w => w.Semantics.LanesForward == 2 && w.Semantics.LanesBackward == 1
                    || w.Semantics.LanesForward == 1 && w.Semantics.LanesBackward == 2)
                .Select(w => RoadsLayer.SourceId(w)).ToHashSet(StringComparer.Ordinal);
            var types = catalogue.Types.ToDictionary(t => t.PrefabId, StringComparer.Ordinal);
            var represented = roads.Submissions.Where(s => s.Level == 0 && mapped.Contains(s.SourceId)).ToLookup(s => s.SourceId);
            int exact = represented.Count(g => g.All(s => IsTwoPlusOne(types[s.PrefabId])));
            int tooWide = represented.Count(g => g.Any(s => types[s.PrefabId].ForwardLanes == 2 && types[s.PrefabId].BackwardLanes == 2));
            Console.WriteLine($"San Francisco asymmetric streets: {exact} ground ways mapped 2+1 have only 2+1 types, "
                + $"{tooWide} use a 2+2 type, of {represented.Count} represented ways mapped 2+1");
            Check(exact > 200, "many recorded San Francisco ways use a 2+1 road type");
            Check(tooWide < 100, "far fewer recorded San Francisco 2+1 ways use a 2+2 type");
            RoadRealismScore score = RoadRealismScore.Measure(result, request);
            Console.WriteLine($"San Francisco lost highway routes: {score.LostHighwayRoutes}. {roads.StreetScoreNote}");
            // The frozen realism-score/3 baseline lost 300 pairs. Its 5% tolerance is 15.
            Check(score.LostHighwayRoutes <= 315, "short asymmetric streets preserve San Francisco highway routes");
            const string connector = "osm:way:406944763";
            Check(KeepsMappedLanes(connector, 3, 2)
                && result.Report.Layers.Single(layer => layer.Layer == Layer.Roads).Entries.Any(entry =>
                    entry.Feature.StartsWith("road " + connector + " ", StringComparison.Ordinal)
                    && entry.Outcome == Outcome.Approximated && entry.Reason.Contains("keeping its mapped lanes and both junctions")),
                "the Harrison Street connector keeps its mapped 3+2 lanes and the Import report records the lengthening");
            const string duboceArm = "osm:way:564392655";
            const string duboceJunction = "osm:node:5437876968:family:road";
            var sourceJunction = roads.SourceContext!.LocalToCS2(roads.SourceGraph!.GetNode(duboceJunction).Coordinate);
            double[] armOffsets = roads.Submissions.Where(s => s.SourceId == duboceArm)
                .SelectMany(s => new[] { (s.StartEndpoint, s.Start), (s.EndEndpoint, s.End) })
                .Where(end => end.Item1 == duboceJunction)
                .Select(end => StreetScores.Distance(end.Item2, new RoadPoint(sourceJunction.X, sourceJunction.Z))).ToArray();
            Console.WriteLine($"Duboce Avenue service arm: {string.Join(", ", armOffsets)} m from its source junction");
            Check(armOffsets.Length > 0 && armOffsets.All(offset => offset <= StreetScores.MaximumEndMove)
                && KeepsMappedLanes("osm:way:1120103262", 3, 1),
                "the Duboce Avenue connector keeps its mapped 3+1 lanes and does not push the service arm beyond its movement limit");
            return PlaceSuites.Ran(suite, 5);

            bool KeepsMappedLanes(string source, int forward, int backward) => roads.Submissions.Any(road =>
                road.SourceId == source && road.Level == 0 && types.TryGetValue(road.PrefabId, out RoadType? type)
                && type.ForwardLanes == forward && type.BackwardLanes == backward);
        }

        private static bool IsTwoPlusOne(RoadType type) => type.ForwardLanes == 2 && type.BackwardLanes == 1
            || type.ForwardLanes == 1 && type.BackwardLanes == 2;

        private static async Task<int> ExactTypeAndFallback()
        {
            const string symmetric = "RoadPrefab:Medium Road";
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -400, 0).Node(2, 200, 0).Node(3, 400, 0)
                .Way(10, new[] { ("name", "Broadway") }.Concat(Tags("2", "1")).ToArray(), 1, 2)
                .Way(20, new[] { ("name", "Broadway") }.Concat(Tags("1", "1")).ToArray(), 2, 3);

            (RoadsPlan? roads, LayerReport report) = await osm.PlanAsync();
            Check(roads!.Submissions.Count > 0 && roads.Submissions.All(s => s.PrefabId == "RoadPrefab:Small Road Asymmetric"),
                "a compatible block takes one asymmetric type");
            Check(report.Entries.Any(e => e.Feature.StartsWith("road osm:way:20 ", StringComparison.Ordinal)
                && e.Outcome == Outcome.Approximated && e.Reason.Contains("gives this way 2 forward and 1 backward lanes")),
                "the report gives the asymmetric lane counts when they differ from the source way");

            RoadCatalogue captured = RoadsLayerTests.FixtureCatalogue();
            var withoutExact = new RoadCatalogue(captured.GameVersion, captured.Types.Where(t => !IsTwoPlusOne(t)));
            (roads, _) = await osm.PlanAsync(withoutExact);
            Check(roads!.Submissions.Count > 0 && roads.Submissions.All(s => s.PrefabId == symmetric),
                "without an exact asymmetric type, the block keeps its prior symmetric type");
            return 3;
        }


        private static (string, string)[] Tags(string forward, string backward) =>
            new[] { ("highway", "primary"), ("lanes:forward", forward), ("lanes:backward", backward) };

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception("Check failed: " + message);
        }
    }
}
