using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    internal static class RoadBumpsTests
    {
        private static readonly Dictionary<string, (int Reversals, int Humps, int HighwayReversals, int HighwayHumps)> Limits = new()
        {
            // (20, 12, 2, 1) since doubled roads are made one (2026-12-03): one hump fewer, one reversal more, on the roads made one.
            ["honolulu"] = (20, 13, 2, 1),
            ["honolulu-city"] = (155, 253, 18, 31),
            ["san-francisco"] = (163, 357, 20, 15), // 2026-12-04: tight bends eased and built instead of left out as gaps add six reversals on those pieces to (157, 357, 20, 15); 2026-12-02: parting overlapping roads after grading (RoadSpread) adds one hump and two highway humps to (157, 356, 20, 13)
            ["new-york"] = (124, 182, 42, 10),
            ["chongqing"] = (637, 1250, 105, 83),
            ["davis"] = (1, 8, 0, 0),
            ["amsterdam"] = (143, 248, 10, 12),
            // 598 -> 600 reversals (2026-11-30): banks at the sea now rise from the waterline by distance
            // (SeaShaping.CliffRamp), which moves the ground under a few shore roads. Humps and highways unchanged.
            // 600 -> 605 reversals (2026-12-02): parting overlapping roads (RoadSpread); humps fell from 917 to 897.
            // 606 -> 647 reversals (2026-12-04): 180 tight bends that were left out as gaps are eased and built (203 -> 23 left out); the reversals are on those pieces.
            ["monaco"] = (647, 917, 10, 13) // 2026-12-03: (606, 892, 9, 10) since doubled roads are made one: 25 humps fewer, one reversal more
        };

        private static readonly Dictionary<string, (int Wet, int HighwayWet)> WetLimits = new()
        {
            ["honolulu"] = (0, 0),
            ["honolulu-city"] = (1131, 18),
            ["san-francisco"] = (0, 0),
            ["new-york"] = (5, 0),
            ["chongqing"] = (652, 0),
            ["davis"] = (3, 0),
            // 873 -> 878 on highways (2026-12-02): parting overlapping roads (RoadSpread) moves a few carriageways; all roads together fell to 25706.
            ["amsterdam"] = (26216, 878), // ticket 183: the 20 m merge limit keeps a few canal-side junctions apart
            ["monaco"] = (20, 0)
        };

        internal static int Run()
        {
            Check(RoadJunctions.SpansEndpoint(0.5f, new[] { 0.2f, 0.8f }), "both placed arms span the lost junction");
            Check(!RoadJunctions.SpansEndpoint(0.5f, new[] { 0.2f, 0.4f, 0.5f }), "an unrelated edge matching only one side is rejected");

            const int n = 129;
            var terrain = new TerrainPlan(n, 2, new byte[n * n * 2], 100, 0, "test");
            var catalogue = RoadsLayerTests.FixtureCatalogue();
            string prefab = catalogue.Types.First(t => t.Highway).PrefabId;
            RoadSubmission left = Road("a", "j", -100, 0), right = Road("j", "b", 0, 100);
            left.Level = right.Level = 1;
            left.StartHeightMetres = left.StartElevationMetres = 5;
            left.EndHeightMetres = left.EndElevationMetres = 11;
            right.StartHeightMetres = right.StartElevationMetres = 11;
            right.EndHeightMetres = right.EndElevationMetres = 5;
            RoadsFinish.AddRetryParts(left, "left", 8, terrain.HeightAt);
            RoadsFinish.AddRetryParts(right, "right", 8, terrain.HeightAt);
            HighwayGrades.Smooth(new RoadsPlan(new[] { left, right }), catalogue, terrain, terrain.CopyHeights(), null, _ => true, new List<ReportEntry>());
            Check(left.EndHeightMetres == 5 && right.StartHeightMetres == 5, "a deck crest becomes a shared level grade");
            Check(left.RetryParts[0].EndHeightMetres == 5 && right.RetryParts[0].EndHeightMetres == 5
                && left.RetryParts[0].EndEndpoint != right.RetryParts[0].EndEndpoint, "retry parts use the new grade and distinct joins");

            for (int row = 0; row < n; row++)
                for (int col = 0; col < n; col++)
                    terrain.RaiseTo(row, col, Math.Max(0, 4 - Math.Abs(col - n / 2) / 2d));
            var ground = Road("c", "d", -50, 50);
            TerrainPlan streamBank = terrain.CopyHeights();
            HighwayGrades.Smooth(new RoadsPlan(new[] { ground }), catalogue, terrain, terrain.CopyHeights(), null, _ => true, new List<ReportEntry>());
            Check(terrain.HeightAt(0, 0) < 1, "a ground highway hump is removed from its terrain");
            Check(terrain.HeightAt(-50, 0) == 0 && terrain.HeightAt(50, 0) == 0, "grading preserves the outer joins");
            const int waterCells = 32;
            var depths = new float[waterCells * waterCells];
            var surfaces = Enumerable.Repeat(float.NaN, depths.Length).ToArray();
            for (int column = 0; column < waterCells; column++)
                depths[13 * waterCells + column] = surfaces[13 * waterCells + column] = 2;
            var stream = new WaterPlan(waterCells, 256, new bool[depths.Length],
                new[] { new WaterBody(WaterBodyKind.River, "Stream", 2, Array.Empty<WaterSource>()) }, depths, surfaces);
            HighwayGrades.Smooth(new RoadsPlan(new[] { ground }), catalogue, streamBank, streamBank.CopyHeights(), stream, _ => true, new List<ReportEntry>());
            double freeboard = 2 + ChannelGiveWay.FreeboardMetres;
            Check(streamBank.HeightAt(0, 7) >= freeboard && streamBank.HeightAt(0, 8) >= freeboard,
                "grading keeps the bank between the highway and the wet stream above freeboard");
            return 7;

            RoadSubmission Road(string a, string b, double x, double y) => new("road", "osm:way:1", "piece", prefab, a, b,
                new RoadPoint(x, 0), new RoadPoint((x * 2 + y) / 3, 0), new RoadPoint((x + y * 2) / 3, 0), new RoadPoint(y, 0));
        }

        internal static async Task<int> Places()
        {
            int count = 0;
            foreach (TestPlace place in new[] { TestPlaces.Honolulu, TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Amsterdam, TestPlaces.Monaco })
            {
                ISourceData? source = TestPlaces.OpenRecording(place);
                if (source == null) continue;
                var (net, result, request) = await DrivabilityTests.Plan(place, source, gameSettings: true);
                CheckPlace(place.Name, Score(net));
                var wet = WetPoints(net, result.Plan, request.RoadCatalogue!);
                Console.WriteLine(place.Name + " wet road points " + wet);
                CheckWetPoints(place.Name, wet);
                count++;
            }
            return count + await HonoluluCity();
        }

        internal static async Task<int> HonoluluCity()
        {
            TestPlace place = TestPlaces.HonoluluCity;
            ISourceData? source = TestPlaces.OpenHonoluluCityReplay();
            int count = 0;
            foreach (Smoothing smoothing in new[] { Smoothing.Light, Smoothing.Strong })
            {
                string suite = TestPlaces.SuiteName(place) + " " + smoothing;
                if (source == null)
                {
                    PlaceSuites.Skip(suite, place, "recording or replay cache");
                    continue;
                }
                var (net, result, request) = await DrivabilityTests.Plan(place, source, gameSettings: true, smoothing: smoothing);
                if (result.Plan.Roads?.Source != RoadSource.OpenStreetMap)
                {
                    PlaceSuites.Skip(suite, place, "recorded OSM roads for Honolulu City");
                    continue;
                }
                var wet = WetPoints(net, result.Plan, request.RoadCatalogue!);
                Console.WriteLine("honolulu-city " + smoothing + " wet road points " + wet);
                CheckWetPoints(place.Name, wet, smoothing);
                Check(wet.Wet <= 242 && wet.HighwayWet <= 4, "honolulu-city " + smoothing + " wet road points " + wet + " exceeded (242, 4)");
                var bumps = Score(net);
                Console.WriteLine("honolulu-city " + smoothing + " bumps (all reversals, all humps, highway reversals, highway humps) " + bumps);
                Check(bumps.HighwayReversals <= 18, "honolulu-city " + smoothing + " highway reversals " + bumps.HighwayReversals + " exceeded 18");
                CheckNimitzCrossing(net, result.Plan.Roads);
                count += PlaceSuites.Ran(suite, 3);
                if (smoothing == Smoothing.Light) count += FinalRoadWaterTests.Honolulu(result.Plan);
            }
            return count;
        }

        internal static void CheckWetPoints(string place, (int Wet, int HighwayWet) score, Smoothing smoothing = Smoothing.Light)
        {
            var limit = place == "honolulu-city" && smoothing == Smoothing.Strong ? (Wet: 1234, HighwayWet: 14) : WetLimits[place];
            Check(score.Wet <= limit.Wet && score.HighwayWet <= limit.HighwayWet, place + " " + smoothing + " wet road points " + score + " exceeded " + limit);
        }

        internal static void CheckPlace(string place, (int Reversals, int Humps, int HighwayReversals, int HighwayHumps) score, Smoothing smoothing = Smoothing.Light)
        {
            if (!Limits.TryGetValue(place, out var limit)) throw new ArgumentException("No bump score limit for " + place, nameof(place));
            // Strong may add one hump over the 162 replay's 27 to preserve spill freeboard.
            if (place == "honolulu-city" && smoothing == Smoothing.Strong)
                (limit.HighwayReversals, limit.HighwayHumps) = (12, 28);
            Check(score.Reversals <= limit.Reversals && score.Humps <= limit.Humps && score.HighwayReversals <= limit.HighwayReversals
                && score.HighwayHumps <= limit.HighwayHumps, place + " bumps " + score + " exceeded " + limit);
            Console.WriteLine(place + " bumps (all reversals, all humps, highway reversals, highway humps) " + score);
        }

        internal static void CheckNimitzCrossing(Drivability.Net net, RoadsPlan plan)
        {
            const string source = "osm:way:1166114246";
            Drivability.OsmEdge mapped = net.OsmEdges.Single(e => e.SourceId == source);
            RoadSubmission[] pieces = plan.Submissions.Where(s => s.SourceId == source).ToArray();
            var connected = new HashSet<string>(StringComparer.Ordinal) { mapped.From };
            int before;
            do
            {
                before = connected.Count;
                foreach (RoadSubmission piece in pieces)
                    if (connected.Contains(piece.StartEndpoint)) connected.Add(piece.EndEndpoint);
            } while (connected.Count != before);
            Check(connected.Contains(mapped.To) && net.Reasons.TryGetValue(source, out var entry) && entry.Outcome == Outcome.Approximated,
                "Honolulu's mapped Nimitz Highway segment stays connected and has an Approximated outcome");
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception("Road bumps: " + message);
        }

        internal static (int Reversals, int Humps, int HighwayReversals, int HighwayHumps) Score(Drivability.Net net)
        {
            var at = new Dictionary<string, List<(double Grade, bool Highway)>>(StringComparer.Ordinal);
            var highways = net.OsmEdges.Where(e => Cuttings.Carries(e.Highway)).Select(e => e.SourceId).ToHashSet();
            int humps = 0, highwayHumps = 0;
            foreach (Drivability.Piece piece in net.Pieces)
            {
                double[] heights = piece.Heights!;
                bool highway = highways.Contains(piece.SourceId) || piece.Prefab.Contains("Highway", StringComparison.Ordinal);
                if (heights.Max() - Math.Max(heights[0], heights[^1]) > HighwayGrades.HumpMetres
                    || Math.Min(heights[0], heights[^1]) - heights.Min() > HighwayGrades.HumpMetres)
                {
                    humps++;
                    if (highway) highwayHumps++;
                }
                Add(piece.Start, 0, 4);
                Add(piece.End, 16, 12);

                void Add(string id, int end, int inner)
                {
                    var a = piece.Line[end];
                    var b = piece.Line[inner];
                    double distance = Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
                    if (!at.TryGetValue(id, out var grades)) at.Add(id, grades = new List<(double, bool)>());
                    grades.Add((distance > 0.5 ? (heights[inner] - heights[end]) / distance : 0, highway));
                }
            }
            var reversals = at.Values.Where(g => g.Count == 2 && HighwayGrades.Reverses(g[0].Grade, g[1].Grade)).ToArray();
            return (reversals.Length, humps, reversals.Count(g => g[0].Highway && g[1].Highway), highwayHumps);
        }

        internal static (int Wet, int HighwayWet) WetPoints(Drivability.Net net, ImportPlan plan, RoadCatalogue catalogue)
        {
            if (plan.Water == null || plan.Terrain == null || plan.Roads == null) throw new ArgumentException("Wet road scoring needs terrain, water and roads.");
            WaterSpreadResult spread = WaterSpread.Predict(plan.Water, plan.Terrain.HeightAt, plan.Roads.Submissions, ShapeModel.Widths(catalogue));
            var highways = net.OsmEdges.Where(e => Cuttings.Carries(e.Highway)).Select(e => e.SourceId).ToHashSet(StringComparer.Ordinal);
            int wet = 0, highwayWet = 0;
            foreach (Drivability.Piece piece in net.Pieces.Where(p => p.Level >= 0))
                for (int i = 0; i < piece.Line.Length; i++)
                    if (spread.SurfaceAt(piece.Line[i].X, piece.Line[i].Z) - piece.Heights![i] >= WaterSpread.WetMetres)
                    {
                        wet++;
                        if (highways.Contains(piece.SourceId)) highwayWet++;
                    }
            return (wet, highwayWet);
        }
    }
}
