using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Junction clean-up and the pre-check, through the plan seam: small hand-made OpenStreetMap
    /// networks in, road submissions and the Roads report out.
    /// </summary>
    internal static class RoadsCleanupTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await DistinctNodesAtOnePositionBecomeOneJunction();
            checks += await JunctionsCloserThanTheMinimumAreMergedIntoOne();
            checks += await AShortPieceIsAbsorbedIntoItsNeighbour();
            checks += await AShortDeadEndStubIsSkippedWithAReason();
            checks += await ANarrowerTypeIsChosenWhereTheFirstChoiceDoesNotFit();
            checks += await APieceNoTypeFitsBecomesPartOfTheJunction();
            checks += await AShortStreetIsLengthenedAlongTheRoadItContinues();
            checks += await APieceWithNoConnectedOptionIsSkippedNeverForced();
            checks += await AShortPieceIsLengthenedAlongTheRoadItContinues();
            checks += await TheLiveCatalogueGetsTheSameCleanUpAsTheFixture();
            checks += await TwoPiecesOnTopOfEachOtherBetweenTheSameJunctionsBecomeOne();
            checks += await OppositeOneWaysBetweenTheSameJunctionsBecomeOneTwoWayRoad();
            checks += await TwoStreetsFarApartBetweenTheSameJunctionsStayTwo();
            checks += await ParallelArms();
            checks += await PlaceAfterCleanup(TestPlaces.Davis, 10);
            checks += await PlaceAfterCleanup(TestPlaces.SanFrancisco, 30);
            checks += await PlaceAfterCleanup(TestPlaces.Innsbruck, 30);
            checks += await PlaceAfterCleanup(TestPlaces.Amsterdam, 30);
            Console.WriteLine("Roads clean-up tests: PASS (" + checks + " checks)");
            return checks;
        }

        /// <summary>Ticket-126: only the parallel-arm checks.</summary>
        public static async Task<int> ParallelArms()
        {
            int checks = await DividedCrossing(15.4, keepSeparate: true);
            checks += await DividedCrossing(12.37, keepSeparate: true);
            checks += await DividedCrossing(11.9, keepSeparate: false);
            checks += await DividedCrossing(10, keepSeparate: false);
            checks += await DividedCrossing(15.4, keepSeparate: false, roadClass: "trunk");
            checks += await RestrictedMedian(50, keepSeparate: true);
            checks += await RestrictedMedian(21, keepSeparate: false);
            checks += await RestrictedMedian(50, keepSeparate: false, gap: 12.37);
            checks += await MedianBesideAlley();
            checks += await SingleMedian(false, enabled: false);
            checks += await SingleMedian(false);
            checks += await SingleMedian(true, wideAvailable: false);
            checks += await SingleMedian(true);
            checks += await ParkingRowsMergedOntoOneJunctionKeepOneRow();
            checks += await PublicStreetsAlongsideEachOtherAreNeverLeftOut();
            checks += await DeadEndRowsAreLeftOutOnlyWhereTheyLieOnEachOther(6, oneKept: true);
            checks += await DeadEndRowsAreLeftOutOnlyWhereTheyLieOnEachOther(14, oneKept: false);
            Console.WriteLine("Parallel-arm tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> DividedCrossing(double gap, bool keepSeparate, string roadClass = "primary")
        {
            // The carriageways diverge farther along the boulevard. At this crossing their
            // centre lines are just short of the game's minimum connected edge length.
            var boulevard = new[] { ("highway", roadClass), ("name", "Boulevard"), ("oneway", "yes"), ("lanes", "2") };
            var osm = new SyntheticOsm()
                .Node(1, -14, 250).Node(2, -gap / 2, 0).Node(3, -14, -250)
                .Node(4, 14, -250).Node(5, gap / 2, 0).Node(6, 14, 250)
                .Node(7, -200, 0).Node(8, 200, 0)
                .Way(10, boulevard, 1, 2, 3).Way(11, boulevard, 4, 5, 6)
                .Way(12, "tertiary", 7, 2, 5, 8);
            var (plan, report) = await osm.PlanAsync();
            var crossing = plan!.Submissions.Where(p => p.SourceId == "osm:way:12").ToArray();
            if (roadClass == "trunk")
            {
                Check(!report.Entries.Any(e => e.Reason.Contains("median crossing")),
                    "a cross street must not move a trunk road graded as a highway");
                return 1;
            }
            if (!keepSeparate)
            {
                Check(crossing.Length == 2 && crossing[0].EndEndpoint == crossing[1].StartEndpoint,
                    "a median too narrow for a small adjustment keeps the connected junction");
                return 1;
            }
            Check(crossing.Length == 3, "the cross street still spans the median: " + Describe(report));
            var link = crossing.Single(p => Math.Abs(p.Start.X) < 20 && Math.Abs(p.End.X) < 20);
            Check(Distance(link.Start, link.End) >= 16.32 && Math.Abs(link.Start.X + link.End.X) < 0.1,
                "the connector fits without dragging the boulevard to one side");
            foreach (string end in new[] { link.StartEndpoint, link.EndEndpoint })
                Check(plan.Submissions.Count(p => p.StartEndpoint == end || p.EndEndpoint == end) == 4,
                    "both directions of the cross street meet the carriageway");
            Check(report.Entries.Any(e => e.Outcome == Outcome.Approximated && e.Reason.Contains("median crossing")),
                "the crossing adjustment is reported");
            return 5;
        }

        private static async Task<int> RestrictedMedian(double approach, bool keepSeparate, double gap = 13.3)
        {
            // A no-U-turn runs via the cross street. Keep that exact way and both
            // junctions when the surrounding blocks can accommodate the crossing.
            var boulevard = new[] { ("highway", "primary"), ("name", "Boulevard"), ("oneway", "yes"), ("lanes", "2") };
            var osm = new SyntheticOsm()
                .Node(1, -14, 100).Node(2, -gap / 2, 0).Node(3, -14, -100)
                .Node(4, 14, -100).Node(5, gap / 2, 0).Node(6, 14, 100)
                .Node(7, -gap / 2 - approach, 0).Node(8, 100, 0)
                .Way(10, boulevard, 1, 2, 3).Way(11, boulevard, 4, 5, 6)
                .Way(12, "tertiary", 7, 2).Way(13, "tertiary", 2, 5).Way(14, "tertiary", 5, 8)
                .NoUTurnViaWay(100, 10, 13, 11);
            var (plan, report) = await osm.PlanAsync();
            if (!keepSeparate)
            {
                Check(!report.Entries.Any(e => e.Reason.Contains("median crossing")),
                    "a short approach or excessive shift rules out expanding a restricted crossing");
                return 1;
            }
            RoadSubmission? link = plan!.Submissions.SingleOrDefault(s => s.SourceId == "osm:way:13");
            Check(link != null, "the restriction's via way survives: " + Describe(report));
            Check(link!.StartEndpoint.StartsWith("osm:node:2:") && link.EndEndpoint.StartsWith("osm:node:5:"),
                "the via way retains its mapped endpoints in order");
            Check(plan.Submissions.Any(s => s.SourceId == "osm:way:10" && s.EndEndpoint == link.StartEndpoint)
                && plan.Submissions.Any(s => s.SourceId == "osm:way:11" && s.StartEndpoint == link.EndEndpoint),
                "the mapped from and to ways still join the via way");
            return 3;
        }

        private static async Task<int> SingleMedian(bool dividedCrossStreet, bool enabled = true, bool wideAvailable = true)
        {
            int lanes = dividedCrossStreet ? 3 : 2;
            var avenue = new[] { ("highway", "primary"), ("name", "Avenue"), ("oneway", "yes"), ("lanes", lanes.ToString()) };
            var cross = new[] { ("highway", "secondary"), ("name", "Cross"), ("oneway", "yes"), ("lanes", "2") };
            var osm = new SyntheticOsm()
                .Node(1, -85, -12).Node(2, -9.7, -6).Node(3, 9.7, -6).Node(4, 85, -12)
                .Node(5, 85, 12).Node(6, 9.7, 6).Node(7, -9.7, 6).Node(8, -85, 12)
                .Node(9, -11, 85).Node(10, -11, -85).Node(11, 11, -85).Node(12, 11, 85);
            if (dividedCrossStreet)
                osm.Way(10, avenue, 1, 2, 3, 4).Way(11, avenue, 5, 6, 7, 8)
                    .Way(12, cross, 9, 7, 2, 10).Way(13, cross, 11, 3, 6, 12);
            else
                osm.Way(10, avenue, 1, 2, 4).Way(11, avenue, 5, 7, 8).Way(12, "secondary", 9, 7, 2, 10);
            var catalogue = RoadsLayerTests.FixtureCatalogue().WithRoadBuilderTypes(
                (wideAvailable ? RoadBuilderRecipe.All.Append(RoadBuilderRecipe.WideMedian) : RoadBuilderRecipe.All)
                    .Select(r => RoadBuilderRecipeTests.Observed(r)),
                enabled ? new[] { "osm:way:10" } : Array.Empty<string>());
            var (plan, report) = await osm.PlanAsync(catalogue);
            var roads = plan!.Submissions;
            var median = roads.Where(p => p.PrefabId.Contains($"arterial-{lanes}-plus-{lanes}-median")).ToArray();
            if (!enabled || !wideAvailable)
            {
                Check(!roads.Any(p => p.PrefabId.Contains("-median")), "a disabled or unavailable trial must not substitute a narrower median");
                return 1;
            }
            Check(median.Length == (dividedCrossStreet ? 3 : 2), "continuous divided street across the junction: "
                + string.Join(", ", roads.Select(p => p.Name + " " + p.PrefabId)) + Describe(report));
            Check(Connected(roads, osm.At(-85, -12), osm.At(85, -12)) && Connected(roads, osm.At(85, 12), osm.At(-85, 12))
                && Connected(roads, osm.At(-11, 85), osm.At(-11, -85)), "both directions and the crossing stay connected");
            Check(GameShape.Predict(roads, GameShape.Nets(catalogue, FoldRepair.DefaultNodeOffsetMetres)).Count == 0,
                "no folded outlines at the crossing or its transitions");
            Check(report.Entries.Any(e => e.Outcome == Outcome.Approximated && e.Reason.Contains("Road Builder median")), "reported median");
            return 4;
        }

        private static async Task<int> MedianBesideAlley()
        {
            var boulevard = new[] { ("highway", "primary"), ("name", "Boulevard"), ("oneway", "yes"), ("lanes", "2") };
            var osm = new SyntheticOsm()
                .Node(1, -14, 100).Node(2, -7, 0).Node(3, -14, -100)
                .Node(4, 14, -100).Node(5, 7, 0).Node(6, 8, 100)
                .Node(7, 22.6, 0).Node(8, 100, 0).Node(9, 22.6, 70)
                .Way(10, boulevard, 1, 2, 3).Way(11, boulevard, 4, 5, 6)
                .Way(12, "unclassified", 2, 5, 7, 8).Way(13, "service", 7, 9);
            ImportResult result = await osm.PlanLayersAsync(DetailLevel.Everything, Layer.Roads);
            var roads = result.Plan.Roads!.Submissions;
            var street = roads.Where(p => p.SourceId == "osm:way:12").ToArray();
            Check(street.Length == 3 && street.All(p => Distance(p.Start, p.End) >= 16.32),
                "both the crossing and the block up to the alley must fit");
            RoadSubmission alley = roads.Single(p => p.SourceId == "osm:way:13");
            Check(Distance(alley.Start, osm.At(22.6, 0)) <= 2.25 && street.Count(p =>
                p.StartEndpoint == alley.StartEndpoint || p.EndEndpoint == alley.StartEndpoint) == 2,
                "the alley stays on the cross street, near its mapped position");
            Check(Connected(roads, osm.At(-14, 100), osm.At(22.6, 70)), "the far carriageway can reach the alley");
            return 3;
        }

        private static async Task<int> DistinctNodesAtOnePositionBecomeOneJunction()
        {
            // Way 10 runs west to east and has two distinct nodes (2 and 3) at one position; way 20
            // starts at a third node (4) at that same position and runs north.
            var osm = new SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 0, 0).Node(5, 300, 0)
                .Node(4, 0, 0).Node(6, 0, 300)
                .Way(10, "primary", 1, 2, 3, 5)
                .Way(20, "primary", 4, 6);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();

            Check(plan != null, "the Roads Layer is planned: " + Describe(report));
            Check(report.Entries.Count(e => e.Feature.StartsWith("road osm:way:", StringComparison.Ordinal)) == 2, "both roads are in the report: " + Describe(report));
            RoadPoint centre = osm.At(0, 0);
            string[] atCentre = plan!.Submissions.SelectMany(s => new[] { (s.StartEndpoint, s.Start), (s.EndEndpoint, s.End) })
                .Where(e => Distance(e.Item2, centre) < 0.01).Select(e => e.Item1).Distinct().ToArray();
            Check(atCentre.Length == 1, "the roads meet in one junction at the shared position: " + string.Join(", ", atCentre));
            Check(plan.Submissions.Count(s => s.StartEndpoint == atCentre[0] || s.EndEndpoint == atCentre[0]) == 3, "three road ends meet at that junction");
            return 4;
        }

        private static async Task<int> JunctionsCloserThanTheMinimumAreMergedIntoOne()
        {
            // Way 10 runs west to east through two junctions 6 m apart: way 20 leaves the first to
            // the north, way 30 leaves the second to the south. No road type can span 6 m between
            // two junctions, so the two become one junction halfway between them.
            var osm = new SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 6, 0).Node(4, 300, 0)
                .Node(5, 0, 300).Node(6, 6, -300)
                .Way(10, "primary", 1, 2, 3, 4)
                .Way(20, "primary", 2, 5)
                .Way(30, "primary", 3, 6);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned: " + Describe(report));

            RoadPoint middle = osm.At(3, 0);
            var atMiddle = plan!.Submissions.SelectMany(s => new[] { (Id: s.StartEndpoint, Point: s.Start), (Id: s.EndEndpoint, Point: s.End) })
                .Where(e => Distance(e.Point, middle) < 0.01).ToArray();
            Check(atMiddle.Select(e => e.Id).Distinct().Count() == 1 && atMiddle.Length == 4,
                "four road ends meet in one junction halfway between the two: " + string.Join(", ", atMiddle.Select(e => e.Id + "@" + e.Point)));
            int checks = 1 + NoSubmissionIsShorterThanItsMinimum(plan, RoadsLayerTests.FixtureCatalogue());

            Check(plan.JunctionsMerged == 1, "the plan counts one merge, not " + plan.JunctionsMerged);
            ReportEntry road = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:10 ", StringComparison.Ordinal));
            Check(road.Outcome == Outcome.Approximated && road.Reason.Contains("merged"), "the road between the merged junctions is approximated with the reason: " + road.Outcome + " " + road.Reason);
            return checks + 3;
        }

        private static async Task<int> AShortPieceIsAbsorbedIntoItsNeighbour()
        {
            // Three primary roads end to end along one straight line; the middle one is 5 m long.
            var osm = new SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 5, 0).Node(4, 300, 0)
                .Way(10, "primary", 1, 2)
                .Way(11, "primary", 2, 3)
                .Way(12, "primary", 3, 4);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned: " + Describe(report));
            int checks = 1 + NoSubmissionIsShorterThanItsMinimum(plan!, RoadsLayerTests.FixtureCatalogue());

            // Still one continuous road from end to end.
            RoadPoint west = osm.At(-300, 0), east = osm.At(300, 0);
            var chain = plan!.Submissions.ToArray();
            var degree = chain.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).GroupBy(e => e).ToDictionary(g => g.Key, g => g.Count());
            Check(degree.Count(d => d.Value == 1) == 2 && degree.All(d => d.Value <= 2), "the roads still form one chain: " + string.Join(", ", chain.Select(s => s.ToString())));
            Check(chain.Any(s => Distance(s.Start, west) < 0.01 || Distance(s.End, west) < 0.01) && chain.Any(s => Distance(s.Start, east) < 0.01 || Distance(s.End, east) < 0.01),
                "the chain still reaches both ends");
            Check(plan.Submissions.All(s => s.SourceId != "osm:way:11"), "the 5 m road has no submission of its own");
            ReportEntry shortRoad = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:11 ", StringComparison.Ordinal));
            Check(shortRoad.Outcome == Outcome.Approximated && shortRoad.Reason.Contains("absorbed"),
                "the 5 m road is reported as absorbed: " + shortRoad.Outcome + " " + shortRoad.Reason);
            return checks + 4;
        }

        private static async Task<int> AShortDeadEndStubIsSkippedWithAReason()
        {
            // A 6 m primary stub leaves the middle of a long primary road and ends nowhere.
            var osm = new SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 300, 0).Node(4, 0, 6)
                .Way(10, "primary", 1, 2, 3)
                .Way(20, "primary", 2, 4);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned: " + Describe(report));
            int checks = 1 + NoSubmissionIsShorterThanItsMinimum(plan!, RoadsLayerTests.FixtureCatalogue());
            Check(plan!.Submissions.All(s => s.SourceId != "osm:way:20"), "the stub is not submitted");
            ReportEntry stub = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:20 ", StringComparison.Ordinal));
            Check(stub.Outcome == Outcome.Skipped && stub.Reason.Contains("dead end"), "the stub is skipped with the reason: " + stub.Outcome + " " + stub.Reason);
            Check(plan.Submissions.Where(s => s.SourceId == "osm:way:10").Sum(s => Length(s)) > 599, "the long road is untouched");
            return checks + 3;
        }

        private static async Task<int> ANarrowerTypeIsChosenWhereTheFirstChoiceDoesNotFit()
        {
            // Two junctions 24.2 m apart on a primary road: too short for a 24 m wide Medium Road
            // (24.32 m between junctions) but long enough for a 16 m Small Road (16.32 m). (Closer
            // than 24 m the two junctions' road surfaces overlap and they become one junction.)
            var osm = new SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 24.2, 0).Node(4, 300, 0)
                .Node(5, 0, 300).Node(6, 24.2, -300)
                .Way(10, "primary", 1, 2, 3, 4)
                .Way(20, "primary", 2, 5)
                .Way(30, "primary", 3, 6);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned: " + Describe(report));
            int checks = 1 + NoSubmissionIsShorterThanItsMinimum(plan!, RoadsLayerTests.FixtureCatalogue());

            RoadSubmission middle = plan!.Submissions.Single(s => s.SourceId == "osm:way:10" && Math.Abs(Length(s) - 24.2) < 0.5);
            Check(middle.PrefabId == "RoadPrefab:Small Road", "the 24.2 m piece is a Small Road, not " + middle.PrefabId);
            Check(plan.Submissions.Where(s => s != middle).All(s => s.PrefabId == "RoadPrefab:Medium Road"), "the other pieces keep the Medium Road");
            ReportEntry road = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:10 ", StringComparison.Ordinal));
            Check(road.Outcome == Outcome.Approximated && road.Reason.Contains("narrower"), "the road is approximated, naming the narrower type: " + road.Outcome + " " + road.Reason);
            return checks + 3;
        }

        /// <summary>
        /// Ticket-120 (reported by the owner: imported streets not connected where they should be): a 10 m two-way
        /// primary link between a junction and a one-way road. Nothing can absorb it and no type fits
        /// 10 m between two junctions, so CS2 cannot build it; left out, the one-way road would start
        /// in a dead end. The one-way road beyond is only 20 m to the next junction, too short to give
        /// the link length, so the link's two ends become one junction: the one-way road starts at the
        /// junction (its end moved 10 m, reported), still one-way in its own direction.
        /// </summary>
        private static async Task<int> APieceNoTypeFitsBecomesPartOfTheJunction()
        {
            var osm = new SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 300, 0).Node(4, 0, 10).Node(5, 0, 30).Node(6, -300, 30).Node(7, 300, 30)
                .Way(10, "primary", 1, 2, 3)
                .Way(20, "primary", 2, 4)
                .Way(21, new[] { ("highway", "tertiary"), ("oneway", "yes") }, 4, 5)
                .Way(30, "tertiary", 6, 5, 7);
            var messages = new List<string>();
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync(progress: new Collect(messages));
            Check(plan != null, "the Roads Layer is planned: " + Describe(report));
            int checks = 1 + NoSubmissionIsShorterThanItsMinimum(plan!, RoadsLayerTests.FixtureCatalogue());

            Check(plan!.Submissions.All(s => s.SourceId != "osm:way:20"), "the 10 m link is not handed to the game");
            Check(plan.Submissions.All(s => s.PredictedRefusal == null), "no road is handed over to be forced");
            RoadSubmission[] main = plan.Submissions.Where(s => s.SourceId == "osm:way:10").ToArray();
            RoadSubmission[] oneWay = plan.Submissions.Where(s => s.SourceId == "osm:way:21").ToArray();
            Check(oneWay.Any(o => main.Any(s => s.StartEndpoint == o.StartEndpoint || s.EndEndpoint == o.StartEndpoint)),
                "the one-way road starts at the junction on the primary road: " + string.Join("; ", plan.Submissions) + " / " + Describe(report));
            Check(oneWay.Any(o => Distance(o.End, osm.At(0, 30)) < 0.01), "the one-way road still runs towards its own end (not reversed): " + string.Join("; ", oneWay.Select(o => o.ToString())));
            ReportEntry link = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:20 ", StringComparison.Ordinal));
            Check(link.Outcome != Outcome.Built && link.Reason.Contains("merged into one junction"), "the link says its ends became one junction: " + link.Outcome + " " + link.Reason);
            ReportEntry road = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:21 ", StringComparison.Ordinal));
            Check(road.Outcome == Outcome.Approximated && road.Reason.Contains("moved 10.0 m"), "the one-way road reports its end moved 10 m: " + road.Outcome + " " + road.Reason);
            Check(messages.Any(m => m.Contains("largest end move 10.0 m")), "the clean-up reports the largest end move: " + messages.LastOrDefault(m => m.Contains("clean-up")));
            return checks + 7;
        }

        /// <summary>
        /// Cleanup still lengthens this short link into its continuation when no street block
        /// was simplified here. Its from-junction and the continuation's far end stay fixed.
        /// </summary>
        private static async Task<int> AShortStreetIsLengthenedAlongTheRoadItContinues()
        {
            var osm = new SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 300, 0).Node(4, 0, 10).Node(5, 0, 300)
                .Way(10, "primary", 1, 2, 3)
                .Way(20, "primary", 2, 4)
                .Way(21, new[] { ("highway", "tertiary"), ("oneway", "yes") }, 4, 5);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned: " + Describe(report));
            int checks = 1 + NoSubmissionIsShorterThanItsMinimum(plan!, RoadsLayerTests.FixtureCatalogue());
            RoadSubmission? link = plan!.Submissions.SingleOrDefault(s => s.SourceId == "osm:way:20");
            Check(link != null && (Distance(link.Start, osm.At(0, 0)) < 0.01 || Distance(link.End, osm.At(0, 0)) < 0.01),
                "the link is built from the junction: " + string.Join("; ", plan.Submissions));
            string linkEnd = Distance(link!.Start, osm.At(0, 0)) < 0.01 ? link.EndEndpoint : link.StartEndpoint;
            RoadSubmission[] oneWay = plan.Submissions.Where(s => s.SourceId == "osm:way:21").ToArray();
            Check(oneWay.Any(o => o.StartEndpoint == linkEnd) && oneWay.Any(o => Distance(o.End, osm.At(0, 300)) < 0.01),
                "the one-way road runs from the link's end to its own end: " + string.Join("; ", oneWay.Select(o => o.ToString())));
            ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:20 ", StringComparison.Ordinal));
            Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains("lengthened"),
                "the link says it was lengthened: " + entry.Outcome + " " + entry.Reason);
            return checks + 3;
        }

        /// <summary>
        /// Ticket-120: where no connected option exists the piece is still left out, with the reason.
        /// The same 10 m link, but the road beyond it is a bridge: a bridge end is not moved onto a
        /// junction, the link is too short to build, and its neighbour is no motorway to lengthen it along.
        /// </summary>
        private static async Task<int> APieceWithNoConnectedOptionIsSkippedNeverForced()
        {
            var osm = new SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 300, 0).Node(4, 0, 10).Node(5, 0, 300)
                .Way(10, "primary", 1, 2, 3)
                .Way(20, "primary", 2, 4)
                .Way(21, new[] { ("highway", "tertiary"), ("oneway", "yes"), ("bridge", "yes"), ("layer", "1") }, 4, 5);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned: " + Describe(report));
            Check(plan!.Submissions.All(s => s.SourceId != "osm:way:20"), "the 10 m link is not handed to the game");
            ReportEntry link = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:20 ", StringComparison.Ordinal));
            Check(link.Outcome == Outcome.Skipped && link.Reason.Contains("shorter than CS2 can build"), "the link is skipped with the reason: " + link.Outcome + " " + link.Reason);
            Check(plan.Submissions.All(s => s.PredictedRefusal == null), "no road is handed over to be forced");
            return 4;
        }

        /// <summary>
        /// Ticket #110 (SF: the US 101 ramp onto I 80 stopped 10 m short of the motorway in the air): a
        /// 10 m one-way ramp between a motorway junction and the long one-way ramp it continues end to end
        /// is too short to build, but left out it would leave that ramp ending in a dead end. The join
        /// between them moves along the long ramp until the short one is long enough; both keep their ends.
        /// (The same 10 m street link is left out: see APieceNoTypeFitsIsSkippedNeverForced.)
        /// </summary>
        private static async Task<int> AShortPieceIsLengthenedAlongTheRoadItContinues()
        {
            var osm = new SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 300, 0).Node(4, 0, 10).Node(5, 0, 300)
                .Way(10, new[] { ("highway", "motorway"), ("oneway", "yes") }, 1, 2, 3)
                .Way(20, new[] { ("highway", "motorway_link"), ("oneway", "no") }, 2, 4)
                .Way(21, new[] { ("highway", "motorway"), ("oneway", "yes") }, 4, 5);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned: " + Describe(report));
            int checks = 1 + NoSubmissionIsShorterThanItsMinimum(plan!, RoadsLayerTests.FixtureCatalogue());

            RoadSubmission? found = plan!.Submissions.SingleOrDefault(s => s.SourceId == "osm:way:20");
            Check(found != null, "the short ramp is built: " + Describe(report));
            RoadSubmission link = found!;
            RoadSubmission[] road = plan.Submissions.Where(s => s.SourceId == "osm:way:21").ToArray();
            Check(Distance(link.Start, osm.At(0, 0)) < 0.01 || Distance(link.End, osm.At(0, 0)) < 0.01, "the link still starts at the junction");
            Check(road.Any(s => Distance(s.End, osm.At(0, 300)) < 0.01) && road.Any(s => s.StartEndpoint == link.EndEndpoint || s.StartEndpoint == link.StartEndpoint),
                "the one-way road still reaches its end and starts where the link ends: " + string.Join("; ", plan.Submissions));
            Check(Length(link) > 16.3 && Length(link) < 30, "the link is lengthened past its 16.3 m minimum, not " + Length(link).ToString("0.0", CultureInfo.InvariantCulture) + " m");
            ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:20 ", StringComparison.Ordinal));
            Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains("lengthened"), "the link says it was lengthened: " + entry.Outcome + " " + entry.Reason);
            ReportEntry other = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:21 ", StringComparison.Ordinal));
            Check(other.Reason.Contains("moved back along it"), "the one-way road says its end moved: " + other.Outcome + " " + other.Reason);
            return checks + 5;
        }

        /// <summary>
        /// A ramp mapped on top of a street between the same two junctions (SF: the motorway link
        /// 185227698 on 13th Street 185227692 under the Central Freeway) is a closed loop of two
        /// pieces whose road surfaces lie on each other: the game folds both junctions. One piece
        /// is built; the other road says it was joined into it.
        /// </summary>
        private static async Task<int> TwoPiecesOnTopOfEachOtherBetweenTheSameJunctionsBecomeOne()
        {
            var osm = new SyntheticOsm()
                .Node(1, 0, 0).Node(2, 60, 1.5).Node(3, 120, 0).Node(4, -300, 0).Node(5, 400, 0)
                .Way(10, new[] { ("highway", "secondary"), ("oneway", "yes"), ("name", "Thirteenth Street") }, 1, 2, 3)
                .Way(11, new[] { ("highway", "motorway_link"), ("oneway", "yes") }, 1, 3)
                .Way(20, "secondary", 4, 1)
                .Way(21, "secondary", 3, 5);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned: " + Describe(report));
            RoadSubmission[] between = Between(plan!, osm.At(0, 0), osm.At(120, 0));
            Check(between.Length == 1, "one piece joins the two junctions, not " + between.Length + ": " + string.Join(", ", between.Select(s => s.SourceId)));
            string gone = between[0].SourceId == "osm:way:10" ? "osm:way:11" : "osm:way:10";
            ReportEntry joined = report.Entries.Single(e => e.Feature.StartsWith("road " + gone + " ", StringComparison.Ordinal));
            Check(joined.Outcome == Outcome.Approximated && joined.Reason.Contains("on top of"), "the other road says it was joined: " + joined.Outcome + " " + joined.Reason);
            return 3;
        }

        /// <summary>
        /// Two opposite one-way roads between the same two junctions, a few metres apart (SF: the
        /// carriageways of Duboce Avenue pulled onto one junction at each end), become one two-way road.
        /// </summary>
        private static async Task<int> OppositeOneWaysBetweenTheSameJunctionsBecomeOneTwoWayRoad()
        {
            var osm = new SyntheticOsm()
                .Node(1, 0, 0).Node(2, 60, 2).Node(3, 120, 0).Node(6, 60, -2).Node(4, -300, 0).Node(5, 400, 0)
                .Way(10, new[] { ("highway", "secondary"), ("oneway", "yes"), ("name", "A Street") }, 1, 2, 3)
                .Way(11, new[] { ("highway", "secondary"), ("oneway", "yes"), ("name", "B Street") }, 3, 6, 1)
                .Way(20, "secondary", 4, 1)
                .Way(21, "secondary", 3, 5);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned: " + Describe(report));
            RoadSubmission[] between = Between(plan!, osm.At(0, 0), osm.At(120, 0));
            Check(between.Length == 1, "one piece joins the two junctions, not " + between.Length);
            RoadType type = RoadsLayerTests.FixtureCatalogue().Types.First(t => t.PrefabId == between[0].PrefabId);
            Check(!type.OneWay, "it is a two-way road, not " + type.PrefabId);
            Check(report.Entries.Where(e => e.Feature.StartsWith("road osm:way:1", StringComparison.Ordinal)).All(e => e.Outcome == Outcome.Approximated && e.Reason.Contains("two-way")),
                "both roads say they became one two-way road: " + Describe(report));
            return 4;
        }

        /// <summary>A real loop, two streets 40 m apart between the same junctions, is left alone.</summary>
        private static async Task<int> TwoStreetsFarApartBetweenTheSameJunctionsStayTwo()
        {
            var osm = new SyntheticOsm()
                .Node(1, 0, 0).Node(2, 60, 20).Node(3, 120, 0).Node(6, 60, -20).Node(4, -300, 0).Node(5, 400, 0)
                .Way(10, new[] { ("highway", "secondary"), ("oneway", "yes"), ("name", "A Street") }, 1, 2, 3)
                .Way(11, new[] { ("highway", "secondary"), ("oneway", "yes"), ("name", "B Street") }, 3, 6, 1)
                .Way(20, "secondary", 4, 1)
                .Way(21, "secondary", 3, 5);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned: " + Describe(report));
            Check(plan!.Submissions.Count(s => s.SourceId == "osm:way:10") > 0 && plan.Submissions.Count(s => s.SourceId == "osm:way:11") > 0,
                "both streets are kept: " + string.Join(", ", plan.Submissions.Select(s => s.SourceId + " " + s)) + " " + Describe(report));
            return 2;
        }

        /// <summary>
        /// Ticket-126 (Honolulu parking lots): parking rows leave a circulation aisle every 6 m, all
        /// parallel, and join a rear aisle. The aisle pieces between them are too short for any road, so
        /// their junctions become one, and the rows would then leave one junction side by side (the game
        /// folds such a junction). A row whose connection another row and the rear aisle already make is
        /// left out instead, with the reason; the rear aisle stays reachable.
        /// </summary>
        private static (SyntheticOsm Osm, long[] Rows) ParkingRows(string rowHighway)
        {
            var osm = new SyntheticOsm()
                .Node(1, -200, 0).Node(2, -40, 0).Node(3, 60, 0).Node(4, 200, 0)
                .Node(10, -20, 20).Node(11, 0, 20).Node(12, 6, 20).Node(13, 12, 20).Node(14, 40, 20)
                .Node(21, 0, 50).Node(22, 6, 70).Node(23, 12, 90).Node(24, 40, 150)
                .Way(1, new[] { ("highway", "residential"), ("name", "Front Street") }, 1, 2, 3, 4)
                .Way(100, "service", 2, 10, 11, 12, 13, 14, 3)
                .Way(200, "service", 21, 22, 23, 24)
                .Way(301, rowHighway, 11, 21)
                .Way(302, rowHighway, 12, 22)
                .Way(303, rowHighway, 13, 23);
            return (osm, new long[] { 301, 302, 303 });
        }

        private static async Task<int> ParkingRowsMergedOntoOneJunctionKeepOneRow()
        {
            (SyntheticOsm osm, long[] rows) = ParkingRows("service");
            ImportResult result = await osm.PlanLayersAsync(DetailLevel.Everything, Layer.Roads);
            RoadsPlan plan = result.Plan.Roads!;
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            string? parallel = ParallelArmsAt(plan.Submissions, 5d);
            Check(parallel == null, "no junction has two arms within 5 degrees: " + parallel);
            string[] kept = rows.Where(r => plan.Submissions.Any(s => s.SourceId == "osm:way:" + r)).Select(r => r.ToString(CultureInfo.InvariantCulture)).ToArray();
            Check(kept.Length >= 1, "at least one parking row is kept");
            Check(Connected(plan.Submissions, osm.At(-200, 0), osm.At(40, 150)), "the rear aisle is still reached from the street: " + string.Join("; ", plan.Submissions));
            foreach (long r in rows.Where(r => !kept.Contains(r.ToString(CultureInfo.InvariantCulture))))
            {
                ReportEntry e = report.Entries.Single(x => x.Feature.StartsWith("road osm:way:" + r + " ", StringComparison.Ordinal));
                Check(e.Outcome == Outcome.Skipped && e.Reason.Contains("alongside"), "a row left out says why: " + e.Outcome + " " + e.Reason);
            }
            return 3 + rows.Length - kept.Length;
        }

        /// <summary>
        /// Ticket-126: dead-end parking rows off a short aisle stretch. Rows 6 m apart lie on each other once their
        /// junctions are one: one of them is left out with the reason. Rows 14 m apart do not (each reaches
        /// its own place), so both are kept even though their junctions still become one.
        /// </summary>
        private static async Task<int> DeadEndRowsAreLeftOutOnlyWhereTheyLieOnEachOther(double spacing, bool oneKept)
        {
            var osm = new SyntheticOsm()
                .Node(1, -200, 0).Node(2, -40, 0).Node(3, 60, 0).Node(4, 200, 0)
                .Node(10, -20, 20).Node(11, 0, 20).Node(12, spacing, 20).Node(14, 40, 20)
                .Node(21, 0, 70).Node(22, spacing, 70)
                .Way(1, new[] { ("highway", "residential"), ("name", "Front Street") }, 1, 2, 3, 4)
                .Way(100, "service", 2, 10, 11, 12, 14, 3)
                .Way(301, "service", 11, 21)
                .Way(302, "service", 12, 22);
            ImportResult result = await osm.PlanLayersAsync(DetailLevel.Everything, Layer.Roads);
            RoadsPlan plan = result.Plan.Roads!;
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            int kept = new[] { 301, 302 }.Count(r => plan.Submissions.Any(s => s.SourceId == "osm:way:" + r));
            Check(kept == (oneKept ? 1 : 2), (oneKept ? "one row is kept" : "both rows are kept") + " (" + spacing + " m apart): " + Describe(report));
            if (oneKept)
                Check(report.Entries.Count(e => e.Outcome == Outcome.Skipped && e.Reason.Contains("alongside")) == 1, "the row left out says why: " + Describe(report));
            return oneKept ? 2 : 1;
        }

        /// <summary>Ticket-126: the same layout with public streets for rows: every street is kept.</summary>
        private static async Task<int> PublicStreetsAlongsideEachOtherAreNeverLeftOut()
        {
            (SyntheticOsm osm, long[] rows) = ParkingRows("residential");
            ImportResult result = await osm.PlanLayersAsync(DetailLevel.Everything, Layer.Roads);
            RoadsPlan plan = result.Plan.Roads!;
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(rows.All(r => plan.Submissions.Any(s => s.SourceId == "osm:way:" + r)), "every street is kept: " + Describe(report));
            Check(report.Entries.All(e => !e.Reason.Contains("alongside")), "no road is left out for running alongside another: " + Describe(report));
            return 2;
        }

        // The first junction where two arms leave within the angle, or null.
        private static string? ParallelArmsAt(IReadOnlyList<RoadSubmission> pieces, double degrees)
        {
            var ends = pieces.SelectMany(s => new[] { (Id: s.StartEndpoint, s.Start, Toward: s.Control1, s.SourceId), (Id: s.EndEndpoint, Start: s.End, Toward: s.Control2, s.SourceId) });
            foreach (var node in ends.GroupBy(e => e.Id))
            {
                var arms = node.ToArray();
                for (int i = 0; i < arms.Length; i++)
                    for (int j = i + 1; j < arms.Length; j++)
                    {
                        double a1 = Math.Atan2(arms[i].Toward.Z - arms[i].Start.Z, arms[i].Toward.X - arms[i].Start.X);
                        double a2 = Math.Atan2(arms[j].Toward.Z - arms[j].Start.Z, arms[j].Toward.X - arms[j].Start.X);
                        double d = Math.Abs(a1 - a2) * 180d / Math.PI;
                        d = Math.Min(d, 360d - d);
                        if (d < degrees) return node.Key + ": " + arms[i].SourceId + " / " + arms[j].SourceId + " " + d.ToString("0.0", CultureInfo.InvariantCulture) + " deg";
                    }
            }
            return null;
        }

        // Whether the pieces join the two positions (ignoring direction).
        private static bool Connected(IReadOnlyList<RoadSubmission> pieces, RoadPoint from, RoadPoint to)
        {
            string? start = pieces.Select(s => Distance(s.Start, from) < 0.5 ? s.StartEndpoint : Distance(s.End, from) < 0.5 ? s.EndEndpoint : null).FirstOrDefault(x => x != null);
            string? goal = pieces.Select(s => Distance(s.Start, to) < 0.5 ? s.StartEndpoint : Distance(s.End, to) < 0.5 ? s.EndEndpoint : null).FirstOrDefault(x => x != null);
            if (start == null || goal == null) return false;
            var seen = new HashSet<string> { start };
            var queue = new Queue<string>(seen);
            while (queue.Count > 0)
            {
                string n = queue.Dequeue();
                if (n == goal) return true;
                foreach (RoadSubmission s in pieces.Where(s => s.StartEndpoint == n || s.EndEndpoint == n))
                    foreach (string m in new[] { s.StartEndpoint, s.EndEndpoint })
                        if (seen.Add(m)) queue.Enqueue(m);
            }
            return false;
        }

        private static RoadSubmission[] Between(RoadsPlan plan, RoadPoint a, RoadPoint b) => plan.Submissions
            .Where(s => (Distance(s.Start, a) < 0.5 && Distance(s.End, b) < 0.5) || (Distance(s.Start, b) < 0.5 && Distance(s.End, a) < 0.5)).ToArray();

        /// <summary>
        /// The game's own catalogue reports a minimum edge length of 0 for ordinary roads (only
        /// fixed-segment bridges set one: Game.Prefabs.NetInitializeSystem, 1.6.4f1). The clean-up
        /// treats 0 like an unknown value and uses the physical floor, so the real export and a
        /// copy whose ground roads have an unknown minimum produce the same plan.
        /// </summary>
        private static async Task<int> TheLiveCatalogueGetsTheSameCleanUpAsTheFixture()
        {
            RoadCatalogue live = RoadsLayerTests.FixtureCatalogue();
            Check(!live.IsProvisional && live.Types.Where(t => t.BuildsOnGround).All(t => t.MinimumEdgeLengthMeters == 0d), "the real export writes minEdge=0 for ground roads");
            var fixture = new RoadCatalogue(live.GameVersion, live.Types.Select(t => !t.BuildsOnGround ? t : new RoadType(t.PrefabId, t.WidthMeters, t.ForwardLanes, t.BackwardLanes,
                t.OneWay, t.Highway, t.BuildsOnGround, t.UpgradeOnly, t.BusLanes, t.TramLanes, t.BikeLanes, t.ParkingLanes, null)), "ground roads' minimum edge length unknown");
            Check(fixture.Types.Where(t => t.BuildsOnGround).All(t => t.MinimumEdgeLengthMeters == null), "the copy leaves the ground roads' minimum unknown");
            var osm = new SyntheticOsm()
                .Node(1, -300, 0).Node(2, 0, 0).Node(3, 12, 0).Node(4, 300, 0)
                .Node(5, 0, 300).Node(6, 12, -300)
                .Way(10, "tertiary", 1, 2, 3, 4)
                .Way(20, "tertiary", 2, 5)
                .Way(30, "tertiary", 3, 6);
            (RoadsPlan? a, LayerReport _) = await osm.PlanAsync(fixture);
            (RoadsPlan? b, LayerReport _) = await osm.PlanAsync(live);
            Check(a != null && b != null, "both are planned");
            Check(a!.Submissions.Select(s => s.ToString()).SequenceEqual(b!.Submissions.Select(s => s.ToString())), "the live catalogue plans exactly what the fixture plans");
            Check(b.JunctionsMerged == 1, "two junctions 12 m apart are merged with the live catalogue too (" + b.JunctionsMerged + ")");
            return 5 + NoSubmissionIsShorterThanItsMinimum(b, live);
        }
        /// <summary>
        /// A recorded place at "Main roads": planned well within the one-minute target, no
        /// submission shorter than its minimum, every main road in the report, and main junctions
        /// that are connected in OpenStreetMap still connected in the plan.
        /// </summary>
        private static async Task<int> PlaceAfterCleanup(TestPlace place, double budgetSeconds)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            OsmMainRoads? osm = recorded == null ? null : await OsmMainRoads.ReadAsync(place, recorded);
            if (recorded == null) return 0;
            if (osm == null) return PlaceSuites.Skip(TestPlaces.SuiteName(place), place, "road recording");

            var messages = new List<string>();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            ImportResult result = await ImportPlanner.PlanAsync(RoadsLayerTests.RoadsRequest(place), recorded, new Collect(messages), CancellationToken.None);
            timer.Stop();
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception(place.Name + " roads were not planned: " + Describe(report));
            Console.WriteLine(place.Name + " main roads: " + plan.Submissions.Count + " submissions in " + timer.Elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture)
                + " s; report " + report.Built + " built, " + report.Approximated + " approximated, " + report.Skipped + " skipped; "
                + plan.JunctionsMerged + " junctions merged; " + plan.Submissions.Count(s => s.PredictedRefusal != null) + " predicted refusals; " + messages.LastOrDefault(m => m.Contains("clean-up")));

            Check(timer.Elapsed.TotalSeconds < budgetSeconds, "planning " + place.Name + " main roads takes under " + budgetSeconds + " s (" + timer.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");
            int checks = 1 + NoSubmissionIsShorterThanItsMinimum(plan, RoadsLayerTests.FixtureCatalogue());

            string[] features = report.Entries.Select(e => e.Feature).ToArray();
            var reported = new HashSet<string>(features.Where(f => f.StartsWith("road osm:way:", StringComparison.Ordinal)).Select(f => f.Split(' ')[1]));
            long[] missing = osm.Ways.Where(w => w.NodesOnMap > 0 && !reported.Contains("osm:way:" + w.Id.ToString(CultureInfo.InvariantCulture))).Select(w => w.Id).ToArray();
            Check(missing.Length == 0, "every main road on the map is in the report; missing: " + string.Join(", ", missing.Take(10)));
            Check(report.Entries.Where(e => e.Outcome != Outcome.Built).All(e => e.Reason.Length > 0), "every road not simply built has a reason");
            string[] farMerges = report.Entries.SelectMany(e => System.Text.RegularExpressions.Regex.Matches(e.Reason, @"moved (\d+(?:\.\d+)?) m onto a merged (?:junction|divided road)")
                .Where(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) > StreetScores.MaximumMergeMove + 0.05).Select(m => e.Feature + ": " + m.Value)).ToArray();
            Check(farMerges.Length == 0, "no merge moves a road end more than " + StreetScores.MaximumMergeMove + " m: " + string.Join("; ", farMerges.Take(5)));
            checks++;

            // Connectivity: OpenStreetMap junctions joined by main roads on the map are still
            // joined in the plan. Each junction is found at a planned road end at its position, or
            // else on the nearest planned road within 20 m (a junction absorbed into a joined curve,
            // or moved by a merge), preferring a road drawn through the junction over an unrelated
            // one that passes closer; junctions with no road near them (all their roads were left
            // out) are not compared. The network compared is the one at ground level, on bridges and
            // in tunnels (changed deliberately by #56: tunnels used to be skipped and left out of it);
            // a bridge or tunnel left out as too steep (#55, #56) joins nothing; a road with a piece too short for CS2
            // left out (never forced, by the spec), or with a bend too tight for any road type to
            // build (the game refuses it as an invalid shape), may be cut there, so it joins nothing either and
            // a junction is not matched to its remaining pieces.
            // Roads are cut their width plus a margin inside the edge of the playable area (the game
            // builds nothing beyond it): two junctions joined only by a road running out past the edge
            // and back are not joined in the plan.
            double half = place.MapSizeMetres / 2 - 40;
            bool OnMap(RoadPoint p) => Math.Abs(p.X) < half && Math.Abs(p.Z) < half;
            var source = new UnionFind<long>();
            var cut = new HashSet<string>(report.Entries.Where(e => e.Reason.Contains("left out rather than forced") || e.Reason.Contains("tighter than half the width of any road type") || e.Reason.Contains("the bridge was not built") || e.Reason.Contains("the tunnel was not built")).Select(e => e.Feature.Split(' ')[1]), StringComparer.Ordinal);
            foreach (OsmWay way in osm.Ways.Where(w => !cut.Contains("osm:way:" + w.Id.ToString(CultureInfo.InvariantCulture))))
                for (int i = 1; i < way.NodeIds.Length; i++)
                    if (OnMap(way.Points[i - 1]) && OnMap(way.Points[i])) source.Union(way.NodeIds[i - 1], way.NodeIds[i]);
            var planned = new UnionFind<string>();
            foreach (RoadSubmission s in plan.Submissions) planned.Union(s.StartEndpoint, s.EndEndpoint);
            var exactEnds = plan.Submissions.SelectMany(s => new[] { (Id: s.StartEndpoint, Point: s.Start), (Id: s.EndEndpoint, Point: s.End) })
                .ToLookup(e => ((long)Math.Floor(e.Point.X / 40), (long)Math.Floor(e.Point.Z / 40)));
            var kept = plan.Submissions.Where(s => !cut.Contains(s.SourceId)).ToArray();
            var onCurves = kept.SelectMany(s => Samples(s).Select(p => (Id: s.StartEndpoint, Point: p)))
                .ToLookup(e => ((long)Math.Floor(e.Point.X / 40), (long)Math.Floor(e.Point.Z / 40)));
            var onOwnCurves = kept.SelectMany(s => Samples(s).Select(p => (Source: s.SourceId, Id: s.StartEndpoint, Point: p)))
                .ToLookup(e => (e.Source, (long)Math.Floor(e.Point.X / 40), (long)Math.Floor(e.Point.Z / 40)), e => (e.Id, e.Point));
            var waysAtNode = osm.Ways.SelectMany(w => w.NodeIds.Select(n => (Node: n, Way: "osm:way:" + w.Id.ToString(CultureInfo.InvariantCulture))))
                .ToLookup(x => x.Node, x => x.Way);
            // A road absorbed into a neighbour or a street block is drawn by the representative way.
            var absorbedInto = report.Entries.Where(e => e.Feature.StartsWith("road ", StringComparison.Ordinal))
                .Select(e => (Way: e.Feature.Split(' ')[1], Match: System.Text.RegularExpressions.Regex.Match(e.Reason,
                    "(?:absorbed into the neighbouring road|simplified into one street block with road) (osm:way:[0-9]+)")))
                .Where(x => x.Match.Success).ToLookup(x => x.Way, x => x.Match.Groups[1].Value);
            string? NearestOwn(OsmNode node, double radius)
            {
                string? best = null; double bestDistance = radius;
                (long cx, long cz) = ((long)Math.Floor(node.Position.X / 40), (long)Math.Floor(node.Position.Z / 40));
                foreach (string way in waysAtNode[node.Id].SelectMany(w => new[] { w }.Concat(absorbedInto[w])).Distinct())
                    for (long dx = -1; dx <= 1; dx++)
                        for (long dz = -1; dz <= 1; dz++)
                            foreach (var e in onOwnCurves[(way, cx + dx, cz + dz)])
                            {
                                double d = Distance(e.Point, node.Position);
                                if (d <= bestDistance) { bestDistance = d; best = e.Id; }
                            }
                return best;
            }
            string? Nearest(ILookup<(long, long), (string Id, RoadPoint Point)> cells, RoadPoint p, double radius)
            {
                (long cx, long cz) = ((long)Math.Floor(p.X / 40), (long)Math.Floor(p.Z / 40));
                string? best = null; double bestDistance = radius;
                for (long dx = -1; dx <= 1; dx++)
                    for (long dz = -1; dz <= 1; dz++)
                        foreach (var e in cells[(cx + dx, cz + dz)])
                        {
                            double d = Distance(e.Point, p);
                            if (d <= bestDistance) { bestDistance = d; best = e.Id; }
                        }
                return best;
            }
            // A carriageway merged with its opposite one is drawn by the merged road, under the other
            // carriageway's id: a junction of it with no road end of its own near is not compared
            // against whatever other road passes nearby (now that bridges join the network, #55,
            // such junctions fall in groups that are compared).
            // (Raised decks merged with the one beside them, ticket #90, likewise.)
            var mergedDivided = new HashSet<string>(report.Entries.Where(e => e.Reason.Contains("merged with its opposite carriageway") || e.Reason.Contains(RoadsReport.RaisedMergedMarker)).Select(e => e.Feature.Split(' ')[1]), StringComparer.Ordinal);
            var componentsBySource = new Dictionary<long, HashSet<string>>();
            var nodeComponent = new List<(long Root, long Node, string Component, RoadPoint At)>();
            int compared = 0;
            foreach (OsmNode node in osm.JunctionNodes)
            {
                bool merged = waysAtNode[node.Id].Any(mergedDivided.Contains);
                string? end = Nearest(exactEnds, node.Position, 0.01) ?? NearestOwn(node, 20) ?? (merged ? null : Nearest(onCurves, node.Position, 20));
                if (end == null) continue;
                long root = source.Find(node.Id);
                if (!componentsBySource.TryGetValue(root, out HashSet<string>? set)) componentsBySource.Add(root, set = new HashSet<string>());
                set.Add(planned.Find(end));
                nodeComponent.Add((root, node.Id, planned.Find(end), node.Position));
                compared++;
            }
            var split = componentsBySource.Where(c => c.Value.Count > 1).ToArray();
            Check(compared > 100, place.Name + ": more than a hundred junctions were compared (" + compared + ")");
            Check(split.Length == 0, place.Name + ": " + split.Length + " connected groups of OpenStreetMap junctions are split in the plan"
                + string.Concat(split.Take(3).Select(c => "; junctions apart from the rest of their group: " + string.Join(", ", nodeComponent.Where(n => n.Root == c.Key)
                    .GroupBy(n => n.Component).OrderBy(g => g.Count()).SkipLast(1).SelectMany(g => g).Take(6).Select(n => n.Node + "@" + n.At)))));
            return checks + 5;
        }

        private sealed class Collect : IProgress<string>
        {
            private readonly List<string> _messages;
            public Collect(List<string> messages) { _messages = messages; }
            public void Report(string value) { lock (_messages) _messages.Add(value); }
        }

        private sealed class UnionFind<T> where T : notnull
        {
            private readonly Dictionary<T, T> _parent = new Dictionary<T, T>();

            public T Find(T x)
            {
                if (!_parent.TryGetValue(x, out T? p)) { _parent[x] = x; return x; }
                if (EqualityComparer<T>.Default.Equals(p, x)) return x;
                T root = Find(p);
                _parent[x] = root;
                return root;
            }

            public void Union(T a, T b)
            {
                T ra = Find(a), rb = Find(b);
                if (!EqualityComparer<T>.Default.Equals(ra, rb)) _parent[ra] = rb;
            }
        }

        /// <summary>
        /// Every submission is at least as long as its road type allows: the largest of half the
        /// road width, the type's minimum edge length and the 8 m physical floor, plus 0.16 m,
        /// doubled when an end meets another road (so a road between two junctions needs at least
        /// 16.32 m). Nothing shorter is handed to the game, whatever the catalogue says.
        /// </summary>
        internal static int NoSubmissionIsShorterThanItsMinimum(RoadsPlan plan, RoadCatalogue catalogue)
        {
            Dictionary<string, RoadType> types = catalogue.Types.ToDictionary(t => t.PrefabId);
            var ends = plan.Submissions.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).GroupBy(e => e).ToDictionary(g => g.Key, g => g.Count());
            int checkedRoads = 0;
            foreach (RoadSubmission s in plan.Submissions)
            {
                RoadType type = types[s.PrefabId];
                double minEdge = Math.Max(8d, type.MinimumEdgeLengthMeters ?? 0d);
                bool connected = ends[s.StartEndpoint] > 1 || ends[s.EndEndpoint] > 1;
                double minimum = (Math.Max(type.WidthMeters / 2, minEdge) + 0.16) * (connected ? 2 : 1);
                double length = Length(s);
                // The clean-up measures with 16 steps, this with 64: allow for the difference.
                Check(length >= minimum - 0.05,
                    "submission " + s + " is " + length.ToString("0.00", CultureInfo.InvariantCulture) + " m, shorter than its minimum "
                    + minimum.ToString("0.00", CultureInfo.InvariantCulture) + " m");
                checkedRoads++;
            }
            return 1;
        }

        private static IEnumerable<RoadPoint> Samples(RoadSubmission s)
        {
            for (int i = 0; i <= 16; i++)
            {
                double t = i / 16d, u = 1 - t;
                yield return new RoadPoint(
                    u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X,
                    u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z);
            }
        }

        private static double Length(RoadSubmission s)
        {
            double length = 0;
            RoadPoint previous = s.Start;
            for (int i = 1; i <= 64; i++)
            {
                double t = i / 64d, u = 1 - t;
                double x = u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X;
                double z = u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z;
                var p = new RoadPoint(x, z);
                length += Distance(previous, p);
                previous = p;
            }
            return length;
        }

        internal static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static string Describe(LayerReport report) => string.Join("; ", report.Entries.Select(e => e.Outcome + " " + e.Feature + ": " + e.Reason));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        /// <summary>A hand-made OpenStreetMap road download around a fixed centre, positions in CS2 metres.</summary>
        internal sealed class SyntheticOsm : ISourceData
        {
            private const double Latitude = 45.0, Longitude = 7.0, MapSize = 2000d;
            private readonly MapCoordinateContext _context = MapCoordinateContext.CreateSquare(new Wgs84Coordinate(Latitude, Longitude), MapSize);
            private readonly StringBuilder _nodes = new StringBuilder();
            private readonly StringBuilder _ways = new StringBuilder();
            private bool _served;

            public SyntheticOsm Node(long id, double x, double z, params (string Key, string Value)[] tags)
            {
                Wgs84Coordinate c = _context.CS2ToReal(new Cs2HorizontalCoordinate(x, z));
                _nodes.Append("<node id=\"").Append(id.ToString(CultureInfo.InvariantCulture))
                    .Append("\" lat=\"").Append(c.LatitudeDegrees.ToString("R", CultureInfo.InvariantCulture))
                    .Append("\" lon=\"").Append(c.LongitudeDegrees.ToString("R", CultureInfo.InvariantCulture)).Append('"');
                if (tags.Length == 0) { _nodes.Append("/>\n"); return this; }
                _nodes.Append(">\n");
                foreach (var t in tags) _nodes.Append("<tag k=\"").Append(t.Key).Append("\" v=\"").Append(t.Value).Append("\"/>\n");
                _nodes.Append("</node>\n");
                return this;
            }

            public SyntheticOsm Way(long id, string highway, params long[] nodes) => Way(id, new[] { ("highway", highway) }, nodes);

            public SyntheticOsm Way(long id, (string Key, string Value)[] tags, params long[] nodes)
            {
                _ways.Append("<way id=\"").Append(id.ToString(CultureInfo.InvariantCulture)).Append("\">\n");
                foreach (long n in nodes) _ways.Append("<nd ref=\"").Append(n.ToString(CultureInfo.InvariantCulture)).Append("\"/>\n");
                foreach (var t in tags) _ways.Append("<tag k=\"").Append(t.Key).Append("\" v=\"").Append(t.Value).Append("\"/>\n");
                _ways.Append("</way>\n");
                return this;
            }

            /// <summary>A relation over ways (a route), for the Paths Layer's Detail levels.</summary>
            public SyntheticOsm Relation(long id, (string Key, string Value)[] tags, params long[] ways)
            {
                _ways.Append("<relation id=\"").Append(id.ToString(CultureInfo.InvariantCulture)).Append("\">\n");
                foreach (long w in ways) _ways.Append("<member type=\"way\" ref=\"").Append(w.ToString(CultureInfo.InvariantCulture)).Append("\" role=\"\"/>\n");
                foreach (var t in tags) _ways.Append("<tag k=\"").Append(t.Key).Append("\" v=\"").Append(t.Value).Append("\"/>\n");
                _ways.Append("</relation>\n");
                return this;
            }

            public SyntheticOsm NoUTurnViaWay(long id, long from, long via, long to)
            {
                _ways.Append(FormattableString.Invariant($"<relation id=\"{id}\">"));
                foreach (var (role, way) in new[] { ("from", from), ("via", via), ("to", to) })
                    _ways.Append(FormattableString.Invariant($"<member type=\"way\" ref=\"{way}\" role=\"{role}\"/>"));
                _ways.Append("<tag k=\"type\" v=\"restriction\"/><tag k=\"restriction\" v=\"no_u_turn\"/></relation>\n");
                return this;
            }

            public RoadPoint At(double x, double z)
            {
                Cs2HorizontalCoordinate p = _context.RealToCS2(_context.CS2ToReal(new Cs2HorizontalCoordinate(x, z)));
                return new RoadPoint(p.X, p.Z);
            }

            public async Task<(RoadsPlan? Plan, LayerReport Report)> PlanAsync(RoadCatalogue? catalogue = null, IProgress<string>? progress = null)
            {
                ImportResult result = await PlanAllAsync(catalogue, progress, Array.Empty<Layer>());
                return (result.Plan.Roads, result.Report.Layers.Single(l => l.Layer == Layer.Roads));
            }

            /// <summary>The whole plan: the Roads Layer, with the Terrain Layer when <see cref="Terrain"/> gave the ground.</summary>
            public Task<ImportResult> PlanAllAsync(RoadCatalogue? catalogue = null, params Layer[] more) => PlanAllAsync(catalogue, null, more);

            private async Task<ImportResult> PlanAllAsync(RoadCatalogue? catalogue, IProgress<string>? progress, Layer[] more)
            {
                _served = false;
                var request = new ImportRequest(Latitude, Longitude, (_height == null ? new[] { Layer.Roads } : new[] { Layer.Terrain, Layer.Roads }).Concat(more), MapSize, smoothing: _smoothing)
                {
                    RoadCatalogue = catalogue ?? RoadsLayerTests.FixtureCatalogue(),
                    DetailLevel = DetailLevel.MainRoads
                };
                return await ImportPlanner.PlanAsync(request, this, progress, CancellationToken.None);
            }

            /// <summary>The plan for exactly these Layers at a Detail level (ticket #54: roads and paths).</summary>
            public async Task<ImportResult> PlanLayersAsync(DetailLevel level, params Layer[] layers)
            {
                _served = false;
                var request = new ImportRequest(Latitude, Longitude, layers, MapSize)
                {
                    // The Rail Layer needs the track types, which only the rail fixture lists.
                    RoadCatalogue = layers.Contains(Layer.Rail) ? RailTests.FixtureCatalogue() : RoadsLayerTests.FixtureCatalogue(),
                    DetailLevel = level,
                    RoadRetryPause = TimeSpan.Zero
                };
                return await ImportPlanner.PlanAsync(request, this, null, CancellationToken.None);
            }

            private Func<double, double, double>? _height;

            /// <summary>
            /// Serves the ground as a Copernicus elevation tile: <paramref name="height"/> (metres above
            /// sea level) at CS2 positions, so the plan includes the Terrain Layer.
            /// </summary>
            public SyntheticOsm Terrain(Func<double, double, double> height) { _height = height; return this; }

            private Smoothing _smoothing = Smoothing.Off;

            /// <summary>Plans the terrain with this smoothing (<see cref="PlanAllAsync"/>).</summary>
            public SyntheticOsm Smoothed(Smoothing smoothing) { _smoothing = smoothing; return this; }

            // A small uncompressed Float32 GeoTIFF in EPSG:4326 around the map, georeferenced by its
            // pixel scale and tie point (the decoder takes the CRS from the request without GeoKeys).
            private byte[] ElevationTile()
            {
                const double step = 0.0002d, margin = 0.03d;
                double west = Longitude - margin, north = Latitude + margin;
                int width = (int)Math.Round(2 * margin / step), height = width;
                using var ms = new MemoryStream();
                using var w = new BinaryWriter(ms, Encoding.ASCII, true);
                const int entries = 13;
                int ifd = 8, scale = ifd + 2 + entries * 12 + 4, tie = scale + 24, pixels = tie + 48;
                w.Write((byte)'I'); w.Write((byte)'I'); w.Write((ushort)42); w.Write((uint)ifd);
                w.Write((ushort)entries);
                void Entry(ushort tag, ushort type, uint count, uint value) { w.Write(tag); w.Write(type); w.Write(count); w.Write(value); }
                Entry(256, 4, 1, (uint)width); Entry(257, 4, 1, (uint)height); Entry(258, 3, 1, 32); Entry(259, 3, 1, 1); Entry(262, 3, 1, 1);
                Entry(273, 4, 1, (uint)pixels); Entry(277, 3, 1, 1); Entry(278, 4, 1, (uint)height); Entry(279, 4, 1, (uint)(width * height * 4));
                Entry(284, 3, 1, 1); Entry(339, 3, 1, 3); Entry(33550, 12, 3, (uint)scale); Entry(33922, 12, 6, (uint)tie);
                w.Write(0u);
                foreach (double v in new[] { step, step, 0d }) w.Write(v);
                foreach (double v in new[] { 0d, 0d, 0d, west, north, 0d }) w.Write(v);
                for (int row = 0; row < height; row++)
                    for (int col = 0; col < width; col++)
                    {
                        Cs2HorizontalCoordinate p = _context.RealToCS2(new Wgs84Coordinate(north - (row + 0.5) * step, west + (col + 0.5) * step));
                        w.Write((float)_height!(p.X, p.Z));
                    }
                return ms.ToArray();
            }

            /// <summary>The whole download as an Overpass server would answer it (ticket 180: a fake network serves it).</summary>
            public string Xml() => "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<osm version=\"0.6\">\n" + _nodes + _ways + "</osm>\n";

            // The whole network comes with the first slice; any further slice is empty. With a
            // terrain, elevation requests get the elevation tile and any other non-road request fails.
            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                string provider = request.Identity.Provider.ProviderId.Value;
                if (_height != null && provider.IndexOf("copernicus", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    byte[] tile = ElevationTile();
                    return Task.FromResult(SourceResponse.Content(() => new MemoryStream(tile)));
                }
                if (_height != null && provider.IndexOf("openstreetmap", StringComparison.OrdinalIgnoreCase) < 0)
                    return Task.FromResult(SourceResponse.Failed(null, "not served by the synthetic source"));
                string xml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<osm version=\"0.6\">\n"
                    + (_served ? string.Empty : _nodes.ToString() + _ways.ToString()) + "</osm>\n";
                _served = true;
                byte[] bytes = Encoding.UTF8.GetBytes(xml);
                return Task.FromResult(SourceResponse.Content(() => new MemoryStream(bytes)));
            }
        }
    }
}
