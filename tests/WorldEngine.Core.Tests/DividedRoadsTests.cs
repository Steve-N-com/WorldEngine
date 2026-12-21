using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using static WorldEngine.Core.Tests.RoadsCleanupTests;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Divided roads through the plan seam: the two one-way carriageways of one road become one
    /// two-way road where the road catalogue has a matching type, and stay apart where they do not.
    /// </summary>
    internal static class DividedRoadsTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await AThirdBranchInsideTheMedianStaysSeparate();
            checks += await ADividedAvenueBecomesOneRoadWithItsJunctions();
            checks += await AClassChangeDoesNotPinchOneBlock();
            checks += await AMotorwayWithAWideMedianStaysTwoRoads();
            checks += await ABridgeLeavingOneCarriagewayKeepsItsEnd();
            checks += await ARampEndingOnOneCarriagewayIsNotJoinedToTheOther(partAtRamp: true);
            checks += await ARampEndingOnOneCarriagewayIsNotJoinedToTheOther(partAtRamp: false);
            checks += await SanFranciscoDividedRoads();
            Console.WriteLine("Divided roads tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static (string, string)[] OneWay(string highway, string name) =>
            new[] { ("highway", highway), ("oneway", "yes"), ("name", name) };

        private static async Task<int> AThirdBranchInsideTheMedianStaysSeparate()
        {
            var avenue = OneWay("primary", "Avenue");
            var osm = new SyntheticOsm()
                .Node(1, -400, -8).Node(2, -200, -8).Node(3, 0, -8).Node(4, 200, -8).Node(5, 400, -8)
                .Node(6, 400, 8).Node(7, -400, 8).Node(8, -60, 2).Node(9, 75, 2).Node(10, 0, -200)
                .Way(10, avenue, 1, 2, 3, 4, 5).Way(11, avenue, 6, 7)
                .Way(12, OneWay("tertiary", "Avenue"), 2, 8, 9, 4)
                .Way(13, "tertiary", 3, 10);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan!.Submissions.Where(s => s.Name == "Avenue").Select(s => s.SourceId).Distinct().Count() == 3,
                "a fork inside the median is not merged across its own side street: " + Describe(report));
            return 1;
        }

        private static async Task<int> AClassChangeDoesNotPinchOneBlock()
        {
            // Both one-ways continue past the short middle block, but a class change
            // breaks the chains there. The outer stretches have a much wider median.
            var main = OneWay("primary", "Avenue");
            var middle = OneWay("tertiary", "Avenue");
            var osm = new SyntheticOsm()
                .Node(1, -400, -30).Node(2, -70, -9).Node(3, 70, -9).Node(4, 400, -30)
                .Node(5, 400, 30).Node(6, 70, 9).Node(7, -70, 9).Node(8, -400, 30)
                .Way(10, main, 1, 2).Way(11, middle, 2, 3).Way(12, main, 3, 4)
                .Way(13, main, 5, 6).Way(14, middle, 6, 7).Way(15, main, 7, 8);
            var (plan, report) = await osm.PlanAsync();
            var avenue = plan!.Submissions.Where(s => s.Name == "Avenue").ToArray();
            Check(avenue.Select(s => s.SourceId).Distinct().Count() == 6 && avenue.All(s => s.Start.Z * s.End.Z > 0),
                "both sides stay on their own side through the middle block: " + Describe(report));
            return 1;
        }

        private static async Task<int> ADividedAvenueBecomesOneRoadWithItsJunctions()
        {
            // "Test Avenue" is two-way west of x = -460 and east of x = 460. In between it splits into
            // an eastbound carriageway at z = +8 and a westbound one at z = -8 (16 m apart). Cross
            // streets at x = -200, 0 and 200 cross both carriageways; a side street at x = 100 meets
            // only the eastbound one.
            var osm = new SyntheticOsm()
                .Node(1, -700, 0).Node(2, -460, 0).Node(3, 460, 0).Node(4, 700, 0)
                .Node(10, -400, 8).Node(11, -200, 8).Node(12, 0, 8).Node(13, 100, 8).Node(14, 200, 8).Node(15, 400, 8)
                .Node(20, 400, -8).Node(21, 200, -8).Node(22, 0, -8).Node(23, -200, -8).Node(24, -400, -8)
                .Node(31, -200, -300).Node(32, -200, 300).Node(33, 0, -300).Node(34, 0, 300).Node(35, 200, -300).Node(36, 200, 300)
                .Node(37, 100, 300)
                .Way(100, new[] { ("highway", "primary"), ("name", "Test Avenue") }, 1, 2)
                .Way(101, new[] { ("highway", "primary"), ("name", "Test Avenue") }, 3, 4)
                .Way(110, OneWay("primary", "Test Avenue"), 2, 10, 11, 12, 13, 14, 15, 3)
                .Way(120, OneWay("primary", "Test Avenue"), 3, 20, 21, 22, 23, 24, 2)
                .Way(201, new[] { ("highway", "tertiary"), ("name", "First Street") }, 31, 23, 11, 32)
                .Way(202, new[] { ("highway", "tertiary"), ("name", "Second Street") }, 33, 22, 12, 34)
                .Way(203, new[] { ("highway", "tertiary"), ("name", "Third Street") }, 35, 21, 14, 36)
                .Way(204, new[] { ("highway", "tertiary"), ("name", "Side Street") }, 13, 37);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned: " + Describe(report));

            var avenue = plan!.Submissions.Where(s => s.Name == "Test Avenue").ToArray();
            Check(avenue.All(s => s.PrefabId.IndexOf("Oneway", StringComparison.Ordinal) < 0),
                "no one-way piece of the avenue is left: " + string.Join(", ", avenue.Select(s => s.ToString())));
            Check(avenue.All(s => Math.Abs(s.Start.Z - osm.At(0, 0).Z) < 0.5 && Math.Abs(s.End.Z - osm.At(0, 0).Z) < 0.5),
                "the avenue runs along the middle between its carriageways: " + string.Join(", ", avenue.Select(s => s.ToString())));

            foreach ((double x, int ends) in new[] { (-200d, 4), (0d, 4), (100d, 3), (200d, 4) })
            {
                RoadPoint at = osm.At(x, 0);
                var here = plan.Submissions.SelectMany(s => new[] { (Id: s.StartEndpoint, Point: s.Start), (Id: s.EndEndpoint, Point: s.End) })
                    .Where(e => Distance(e.Point, at) < 0.5).ToArray();
                Check(here.Length == ends && here.Select(e => e.Id).Distinct().Count() == 1,
                    ends + " road ends meet in one junction on the avenue at x = " + x + ": " + string.Join(", ", here.Select(e => e.Id + "@" + e.Point)));
            }
            Check(plan.Submissions.Where(s => s.Name != "Test Avenue").All(s => Math.Abs(s.Start.Z - s.End.Z) > 100),
                "no cross street piece is left in the median");

            foreach (string way in new[] { "osm:way:110 ", "osm:way:120 " })
            {
                ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road " + way, StringComparison.Ordinal));
                Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains("merged with its opposite carriageway"),
                    "carriageway " + way + "is approximated as merged: " + entry.Outcome + " " + entry.Reason);
            }
            Check(plan.DividedRoadsMerged == 1 && plan.DividedRoadsLeft == 0,
                "one pair merged, none left: " + plan.DividedRoadsMerged + " / " + plan.DividedRoadsLeft);
            return 7 + NoSubmissionIsShorterThanItsMinimum(plan, RoadsLayerTests.FixtureCatalogue());
        }

        /// <summary>
        /// Ticket #78: the avenue of the test above, with a bridge leaving its eastbound carriageway
        /// at x = 100 and crossing a street to the north. The two carriageways still become one road,
        /// but the bridge's end stays where it is mapped (8 m off the middle) and the merged road's
        /// junction is made there; the bridge's end is not moved onto the merged road.
        /// </summary>
        private static async Task<int> ABridgeLeavingOneCarriagewayKeepsItsEnd()
        {
            var osm = new SyntheticOsm()
                .Node(1, -700, 0).Node(2, -460, 0).Node(3, 460, 0).Node(4, 700, 0)
                .Node(10, -400, 8).Node(11, -200, 8).Node(12, 0, 8).Node(13, 100, 8).Node(14, 200, 8).Node(15, 400, 8)
                .Node(20, 400, -8).Node(21, 200, -8).Node(22, 0, -8).Node(23, -200, -8).Node(24, -400, -8)
                .Node(37, 100, 400).Node(38, 100, 900).Node(41, -150, 200).Node(42, 350, 200)
                .Way(100, new[] { ("highway", "primary"), ("name", "Test Avenue") }, 1, 2)
                .Way(101, new[] { ("highway", "primary"), ("name", "Test Avenue") }, 3, 4)
                .Way(110, OneWay("primary", "Test Avenue"), 2, 10, 11, 12, 13, 14, 15, 3)
                .Way(120, OneWay("primary", "Test Avenue"), 3, 20, 21, 22, 23, 24, 2)
                .Way(204, new[] { ("highway", "tertiary"), ("name", "Bridge Street"), ("bridge", "yes"), ("layer", "1") }, 13, 37)
                .Way(205, new[] { ("highway", "tertiary"), ("name", "Bridge Street") }, 37, 38)
                .Way(206, new[] { ("highway", "tertiary"), ("name", "Low Street") }, 41, 42);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null && plan.DividedRoadsMerged == 1, "the carriageways are still merged: " + Describe(report));
            RoadPoint mapped = osm.At(100, 8);
            RoadSubmission deck = plan!.Submissions.Where(s => s.SourceId == "osm:way:204").OrderBy(s => Distance(s.Start, mapped)).First();
            Check(Distance(deck.Start, mapped) < 0.01, "the bridge starts where it is mapped, not " + deck.Start);
            Check(plan.Submissions.Any(s => s.Name == "Test Avenue" && (s.StartEndpoint == deck.StartEndpoint || s.EndEndpoint == deck.StartEndpoint)), "the merged avenue meets the bridge there");
            ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:204 ", StringComparison.Ordinal));
            Check(!entry.Reason.Contains("onto a merged divided road"), "the bridge's end did not move: " + entry.Reason);
            return 4;
        }

        /// <summary>
        /// Ticket #119 (Honolulu, Pali Highway at H-1): an off-ramp ends on the westbound carriageway
        /// at x = 460, where the eastbound one has a junction of its own (North Street) 16 m away that
        /// the map does not link to it. The merged road must not put the ramp's end and the eastbound
        /// junction on one node (the ramp would gain a movement onto the other direction). With
        /// <paramref name="partAtRamp"/> the carriageways part there (the junction would end the
        /// merged stretch; the merge already stopped short there before the fix, kept as a guard);
        /// otherwise they run on paired and meet again at x = 700 (this case joined them before).
        /// </summary>
        private static async Task<int> ARampEndingOnOneCarriagewayIsNotJoinedToTheOther(bool partAtRamp)
        {
            double far = partAtRamp ? 80 : 8;
            var osm = new SyntheticOsm()
                .Node(1, -700, 0).Node(2, -460, 0).Node(3, 700, 0).Node(4, 900, 0)
                .Node(10, -400, 8).Node(11, -200, 8).Node(12, 0, 8).Node(13, 200, 8).Node(16, 460, 8).Node(17, 700, far)
                .Node(26, 700, -far).Node(20, 460, -8).Node(21, 200, -8).Node(22, 0, -8).Node(23, -200, -8).Node(24, -400, -8)
                .Node(31, -200, -300).Node(32, -200, 300).Node(37, 460, 400)
                .Node(40, -700, -500).Node(41, 300, -500).Node(42, 900, -500).Node(43, 460, -250)
                .Way(100, new[] { ("highway", "primary"), ("name", "Test Avenue") }, 1, 2)
                .Way(110, OneWay("primary", "Test Avenue"), 2, 10, 11, 12, 13, 16, 17)
                .Way(120, OneWay("primary", "Test Avenue"), 26, 20, 21, 22, 23, 24, 2)
                .Way(201, new[] { ("highway", "tertiary"), ("name", "First Street") }, 31, 23, 11, 32)
                .Way(204, new[] { ("highway", "tertiary"), ("name", "North Street") }, 16, 37)
                .Way(300, new[] { ("highway", "motorway"), ("oneway", "yes"), ("ref", "I 99") }, 40, 41, 42)
                .Way(301, new[] { ("highway", "motorway_link"), ("oneway", "yes") }, 41, 43, 20);
            if (!partAtRamp) osm.Way(101, new[] { ("highway", "primary"), ("name", "Test Avenue") }, 3, 4).Way(111, OneWay("primary", "Test Avenue"), 17, 3).Way(121, OneWay("primary", "Test Avenue"), 3, 26);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null && plan.DividedRoadsMerged >= 1, "the avenue's carriageways are still merged west of the ramp: " + (plan == null ? Describe(report) : plan.DividedRoadsMerged + " merged"));
            RoadPoint north = osm.At(460, 8);
            string rampEnd = plan!.Submissions.Where(s => s.SourceId == "osm:way:301").Select(s => s.EndEndpoint).Last();
            string northEnd = plan.Submissions.Where(s => s.SourceId == "osm:way:204").OrderBy(s => Distance(s.Start, north)).Select(s => s.StartEndpoint).First();
            Check(rampEnd != northEnd,"the ramp's end and North Street's junction stay apart (" + (partAtRamp ? "carriageways part" : "carriageways run on") + "): both at " + rampEnd);
            Check(plan.Submissions.Any(s => s.Name == "Test Avenue" && (s.StartEndpoint == rampEnd || s.EndEndpoint == rampEnd)), "the ramp still meets the avenue");
            return 3;
        }

        private static async Task<int> AMotorwayWithAWideMedianStaysTwoRoads()
        {
            // Motorway I 99 runs as two carriageways 45 m apart, far wider than any two-way highway
            // type plus a median: they are recognised as a pair but stay two one-way roads.
            var osm = new SyntheticOsm()
                .Node(1, -600, 22.5).Node(2, 0, 22.5).Node(3, 600, 22.5)
                .Node(4, 600, -22.5).Node(5, 0, -22.5).Node(6, -600, -22.5)
                .Way(10, new[] { ("highway", "motorway"), ("ref", "I 99") }, 1, 2, 3)
                .Way(20, new[] { ("highway", "motorway"), ("ref", "I 99") }, 4, 5, 6);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned: " + Describe(report));
            Check(plan!.Submissions.Count > 0 && plan.Submissions.All(s => s.PrefabId.IndexOf("Oneway", StringComparison.Ordinal) >= 0),
                "both carriageways stay one-way roads: " + string.Join(", ", plan.Submissions.Select(s => s.ToString())));
            Check(report.Entries.Where(e => e.Feature.StartsWith("road osm:way:", StringComparison.Ordinal)).All(e => e.Outcome == Outcome.Built),
                "both carriageways are built as they are: " + Describe(report));
            Check(plan.DividedRoadsMerged == 0 && plan.Submissions.Select(s => s.SourceId).Distinct().Count() == 2,
                "the two source carriageways remain separate");
            return 4;
        }

        /// <summary>
        /// San Francisco main roads: a known divided avenue is merged, a motorway with a wide median
        /// is not, and planning stays fast.
        /// </summary>
        private static async Task<int> SanFranciscoDividedRoads()
        {
            TestPlace place = TestPlaces.SanFrancisco;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null)
            {
                Console.WriteLine("SKIP san-francisco divided roads: no recording at " + TestPlaces.RecordingFolder(place));
                return 0;
            }
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var messages = new System.Collections.Generic.List<string>();
            ImportResult result = await ImportPlanner.PlanAsync(RoadsLayerTests.RoadsRequest(place), recorded, new Progress(messages), CancellationToken.None);
            timer.Stop();
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("San Francisco roads were not planned: " + Describe(report));
            Console.WriteLine("san-francisco divided roads: " + plan.DividedRoadsMerged + " merged, " + plan.DividedRoadsLeft + " left; "
                + plan.Submissions.Count + " submissions in " + timer.Elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture) + " s; " + messages.LastOrDefault(m => m.Contains("divided")));
            Check(timer.Elapsed.TotalSeconds < 30, "planning San Francisco main roads stays well under the limit (" + timer.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");

            // Geary Boulevard is a divided avenue in its western part: its carriageways become one
            // two-way road for well over a kilometre, carrying its name.
            var geary = plan.Submissions.Where(s => s.Name == "Geary Boulevard" && s.PrefabId.IndexOf("Oneway", StringComparison.Ordinal) < 0).ToArray();
            double gearyMetres = geary.Sum(s => Distance(s.Start, s.End));
            Check(gearyMetres > 1000, "Geary Boulevard is merged into a two-way road for over a kilometre (" + gearyMetres.ToString("0", CultureInfo.InvariantCulture) + " m)");
            int gearyCarriageways = report.Entries.Count(e => e.Feature.Contains(" Geary Boulevard (") && e.Outcome == Outcome.Approximated && e.Reason.Contains("opposite carriageway"));
            Check(gearyCarriageways >= 20, "Geary Boulevard's carriageways report the merge (" + gearyCarriageways + ")");

            // Presidio Parkway's carriageways 349663308 and 364469663 run about 30 m apart, more
            // than the 4-lane two-way highway (20 m) plus the median allowance: they stay one-way.
            foreach (string way in new[] { "osm:way:349663308", "osm:way:364469663" })
            {
                ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road " + way + " ", StringComparison.Ordinal));
                Check(!entry.Reason.Contains("opposite carriageway"), "Presidio Parkway " + way + " is not merged: " + entry.Reason);
                Check(plan.Submissions.Where(s => s.SourceId == way).All(s => s.PrefabId.IndexOf("Oneway", StringComparison.Ordinal) >= 0),
                    "Presidio Parkway " + way + " stays a one-way road");
            }
            Check(plan.DividedRoadsMerged > 0 && plan.DividedRoadsLeft > 0, "both merged and left pairs are counted");
            return 7;
        }

        private sealed class Progress : IProgress<string>
        {
            private readonly System.Collections.Generic.List<string> _messages;
            public Progress(System.Collections.Generic.List<string> messages) { _messages = messages; }
            public void Report(string value) { lock (_messages) _messages.Add(value); }
        }

        private static string Describe(LayerReport report) => string.Join("; ", report.Entries.Select(e => e.Outcome + " " + e.Feature + ": " + e.Reason));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
