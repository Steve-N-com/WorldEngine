using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using SyntheticOsm = WorldEngine.Core.Tests.RoadsCleanupTests.SyntheticOsm;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The Roundabouts Layer through the plan seam: a small OpenStreetMap roundabout ring becomes
    /// one junction carrying the game's roundabout object, with its approach roads joined to it; a
    /// ring too large for the game's roundabouts stays a ring of one-way roads.
    /// </summary>
    internal static class RoundaboutsTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await SmallRingBecomesOneJunction();
            checks += await LargeRingStaysOneWayRoads();
            checks += await LargestRoundaboutTheMappedRingHolds();
            checks += await CloseJunctionStepsTheSizeDown();
            checks += await ApproachRoadsLeaveStraight();
            checks += await CarriagewaysOnTopOfEachOtherKeepTheRing();
            checks += CarriagewaysFoldingAtTheRingGetNoRoundabout();
            checks += await DividedApproachJoinsAsOneRoad();
            checks += await MiniRoundaboutOnItsJunction();
            checks += await RoundaboutsNeedTheRoadsLayer();
            checks += await ElkGroveRingGetsTheLargestRoundabout();
            checks += await Davis();
            checks += await ElkGroveFromTiles();
            foreach (TestPlace place in new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Amsterdam }) checks += await RingsFromTiles(place);
            foreach (TestPlace place in new[] { TestPlaces.SanFrancisco, TestPlaces.Innsbruck, TestPlaces.Amsterdam, TestPlaces.MountHoreb }) checks += await EveryRoundaboutIsReported(place);
            Console.WriteLine("Roundabout tests: PASS (" + checks + " checks)");
            return checks;
        }

        // A ring of radius 14 m round (0,0) in four quarter ways (junction=roundabout), with four
        // tertiary roads arriving from the west, east, south and north.
        internal static SyntheticOsm FourArmRing(double radius, int firstWay = 100)
        {
            var osm = new SyntheticOsm();
            for (int i = 0; i < 8; i++)
            {
                double a = i * Math.PI / 4;
                osm.Node(10 + i, radius * Math.Cos(a), radius * Math.Sin(a));
            }
            var ring = new[] { ("highway", "tertiary"), ("junction", "roundabout") };
            // Counter-clockwise, as drawn in right-hand traffic.
            osm.Way(firstWay, ring, 10, 11, 12).Way(firstWay + 1, ring, 12, 13, 14).Way(firstWay + 2, ring, 14, 15, 16).Way(firstWay + 3, ring, 16, 17, 10);
            osm.Node(1, 300, 0).Node(2, 0, 300).Node(3, -300, 0).Node(4, 0, -300);
            osm.Way(1, "tertiary", 1, 10).Way(2, "tertiary", 2, 12).Way(3, "tertiary", 3, 14).Way(4, "tertiary", 4, 16);
            return osm;
        }

        // Elk Grove Boulevard / Black Swan Drive, Elk Grove CA (the owner, 2026-11-14): the OpenStreetMap
        // ways round it on 2026-11-14 (api.openstreetmap.org map call), centred on the ring. An
        // unnamed junction=roundabout ring of radius about 24 m with four divided approaches.
        internal static SyntheticOsm ElkGroveBlackSwan()
        {
            var osm = new SyntheticOsm();
            osm.Node(90457059, 76.2, -66.5);
            osm.Node(90457061, 74.1, -74.8);
            osm.Node(90457063, 71.1, -82.8);
            osm.Node(90457065, 64.9, -94.0);
            osm.Node(90457067, 62.4, -97.4);
            osm.Node(90503946, 119.2, -144.8);
            osm.Node(90529857, 177.2, -193.3);
            osm.Node(90392374, 235.2, -241.6);
            osm.Node(90529859, 293.2, -290.0);
            osm.Node(90529861, 349.3, -336.8);
            osm.Node(90310173, 430.4, -404.5);
            osm.Node(90529863, 453.9, -424.3);
            osm.Node(90422020, 523.8, -482.7);
            osm.Node(90529864, 589.3, -537.4);
            osm.Node(90529866, 654.7, -592.1);
            osm.Node(90529868, 712.3, -640.5);
            osm.Node(90529870, 722.4, -651.5);
            osm.Node(90529872, 756.5, -697.7);
            osm.Node(90627499, 54.2, -106.7);
            osm.Node(90627501, 43.7, -115.2);
            osm.Node(90627502, 30.4, -123.0);
            osm.Node(90627503, 20.9, -127.4);
            osm.Node(90627504, 6.1, -132.0);
            osm.Node(90627506, -4.1, -133.9);
            osm.Node(13570822196, -18.4, -135.3);
            osm.Node(90529106, -29.0, -136.4);
            osm.Node(2303376128, 18.8, -15.1);
            osm.Node(2303404673, 31.3, -9.2);
            osm.Node(2303404665, 39.8, -6.2);
            osm.Node(2303404661, 53.4, -4.5);
            osm.Node(90503919, 164.3, -3.1);
            osm.Node(2327594277, 292.6, -2.4);
            osm.Node(5853334798, 315.4, -2.6);
            osm.Node(2303404662, -21.8, -10.7);
            osm.Node(2303376111, -19.1, -15.5);
            osm.Node(2303376113, -14.9, -18.9);
            osm.Node(2303376124, -8.9, -22.4);
            osm.Node(2303376110, -0.9, -24.1);
            osm.Node(2303376119, 8.1, -23.4);
            osm.Node(2303376112, 14.2, -19.9);
            osm.Node(5853926064, -364.9, -7.3);
            osm.Node(13334732841, -352.7, -7.1);
            osm.Node(2303404656, -349.6, -7.0);
            osm.Node(14129459561, -273.7, -6.5);
            osm.Node(4906646006, -234.5, -6.2);
            osm.Node(4906645995, -196.9, -6.0);
            osm.Node(2303404664, -52.4, -5.0);
            osm.Node(13334747828, -40.6, -5.0);
            osm.Node(2303404681, -39.7, -5.0);
            osm.Node(2303404663, -32.9, -5.8);
            osm.Node(2303404669, -26.9, -7.8);
            osm.Node(2303376131, 18.2, 14.6);
            osm.Node(2303376125, 15.8, 25.1);
            osm.Node(2303404675, 15.7, 31.0);
            osm.Node(13334747830, 16.3, 36.0);
            osm.Node(2303376118, 17.4, 44.7);
            osm.Node(90529098, -25.9, -58.5);
            osm.Node(2303404667, -18.1, -49.0);
            osm.Node(13334747829, -11.2, -40.2);
            osm.Node(2303404658, -9.0, -37.4);
            osm.Node(2303404699, 3.0, -27.8);
            osm.Node(2303404686, -18.2, -20.2);
            osm.Node(2303404671, -18.2, -26.9);
            osm.Node(2303404680, -21.3, -35.6);
            osm.Node(2303404700, -25.7, -47.4);
            osm.Node(4937618748, 35.8, 81.8);
            osm.Node(90508459, 44.0, 98.3);
            osm.Node(90508460, 54.1, 120.2);
            osm.Node(90508461, 63.6, 136.8);
            osm.Node(90508462, 98.2, 184.5);
            osm.Node(90508463, 118.8, 167.2);
            osm.Node(90508465, 126.2, 159.4);
            osm.Node(90508467, 147.2, 126.7);
            osm.Node(90508469, 166.7, 96.1);
            osm.Node(90508472, 171.1, 86.4);
            osm.Node(90508474, 173.6, 78.3);
            osm.Node(90508476, 174.9, 69.9);
            osm.Node(90508478, 175.2, 44.0);
            osm.Node(90508480, 237.3, 44.5);
            osm.Node(90508482, 315.0, 44.9);
            osm.Node(13334747831, 10.1, 38.5);
            osm.Node(2303376115, 9.4, 38.0);
            osm.Node(2303376130, -3.3, 26.6);
            osm.Node(2303376122, -7.6, 22.0);
            osm.Node(2303376133, -18.0, 15.1);
            osm.Node(2303404696, -26.0, 10.3);
            osm.Node(2303404677, -32.6, 7.4);
            osm.Node(13334747827, -40.8, 4.8);
            osm.Node(2303404682, -43.0, 4.1);
            osm.Node(2303404674, -58.2, 2.5);
            osm.Node(4906649723, -198.7, 1.9);
            osm.Node(4906646019, -273.9, 1.6);
            osm.Node(2303404679, -350.7, 1.3);
            osm.Node(13334732842, -354.0, 1.6);
            osm.Node(90469648, -365.9, 2.5);
            osm.Node(90392355, 315.1, 5.6);
            osm.Node(2327594276, 293.5, 5.6);
            osm.Node(2303404690, 161.6, 3.6);
            osm.Node(2303404687, 39.4, 4.1);
            osm.Node(2303404684, 27.0, 7.1);
            osm.Node(2303376132, 20.9, 10.6);
            osm.Node(2303376126, -22.2, 8.1);
            osm.Node(2303376116, -23.8, 0.1);
            osm.Node(2303415932, -23.7, -4.2);
            osm.Node(2303376117, 13.6, 18.9);
            osm.Node(2303376129, 6.3, 22.4);
            osm.Node(2303376121, -1.3, 23.4);
            osm.Node(2303376123, -14.9, 18.1);
            osm.Node(2303404666, 22.8, -7.6);
            osm.Node(2303376114, 23.9, -0.1);
            osm.Node(2303404670, 22.9, 6.2);
            osm.Node(90529100, -30.2, -76.2);
            osm.Node(90529102, -31.8, -94.6);
            osm.Node(90529104, -31.2, -113.1);
            osm.Node(90503985, -22.2, -209.1);
            osm.Node(90529108, -19.6, -241.2);
            osm.Node(90529110, -20.0, -256.3);
            osm.Node(90529112, -21.9, -283.7);
            osm.Node(13570822161, -26.5, -345.0);
            osm.Node(90392399, -27.4, -359.4);
            osm.Way(10510199, new[] { ("highway", "residential"), ("name", "Rose Point Court") }, 90457059, 90457061, 90457063, 90457065, 90457067);
            osm.Way(10514145, new[] { ("highway", "residential"), ("oneway", "no"), ("name", "Bovill Drive") }, 90457067, 90503946, 90529857, 90392374, 90529859, 90529861, 90310173, 90529863, 90422020, 90529864, 90529866, 90529868, 90529870, 90529872);
            osm.Way(10520116, new[] { ("highway", "residential"), ("name", "Heather Gate Way") }, 90457067, 90627499, 90627501, 90627502, 90627503, 90627504, 90627506, 13570822196, 90529106);
            osm.Way(221301759, new[] { ("highway", "secondary"), ("oneway", "yes"), ("name", "Elk Grove Boulevard"), ("ref", "CR E12") }, 2303376128, 2303404673, 2303404665, 2303404661, 90503919, 2327594277, 5853334798);
            osm.Way(221301761, new[] { ("highway", "secondary"), ("junction", "roundabout"), ("oneway", "yes"), ("ref", "CR E12") }, 2303404662, 2303376111, 2303376113, 2303376124, 2303376110, 2303376119, 2303376112, 2303376128);
            osm.Way(221305208, new[] { ("highway", "secondary"), ("oneway", "yes"), ("name", "Elk Grove Boulevard"), ("ref", "CR E12") }, 5853926064, 13334732841, 2303404656, 14129459561, 4906646006, 4906645995, 2303404664, 13334747828, 2303404681, 2303404663, 2303404669, 2303404662);
            osm.Way(221305209, new[] { ("highway", "residential"), ("oneway", "yes"), ("name", "Baypoint Way") }, 2303376131, 2303376125, 2303404675, 13334747830, 2303376118);
            osm.Way(221305211, new[] { ("highway", "residential"), ("oneway", "yes"), ("name", "Black Swan Drive") }, 90529098, 2303404667, 13334747829, 2303404658, 2303404699, 2303376119);
            osm.Way(221305212, new[] { ("highway", "residential"), ("oneway", "yes"), ("name", "Black Swan Drive") }, 2303376111, 2303404686, 2303404671, 2303404680, 2303404700, 90529098);
            osm.Way(221305213, new[] { ("highway", "residential"), ("name", "Baypoint Way") }, 2303376118, 4937618748, 90508459, 90508460, 90508461, 90508462, 90508463, 90508465, 90508467, 90508469, 90508472, 90508474, 90508476, 90508478, 90508480, 90508482);
            osm.Way(221305214, new[] { ("highway", "residential"), ("oneway", "yes"), ("name", "Baypoint Way") }, 2303376118, 13334747831, 2303376115, 2303376130, 2303376122);
            osm.Way(221305217, new[] { ("highway", "secondary"), ("oneway", "yes"), ("name", "Elk Grove Boulevard"), ("ref", "CR E12") }, 2303376133, 2303404696, 2303404677, 13334747827, 2303404682, 2303404674, 4906649723, 4906646019, 2303404679, 13334732842, 90469648);
            osm.Way(223916063, new[] { ("highway", "secondary"), ("oneway", "yes"), ("name", "Elk Grove Boulevard"), ("ref", "CR E12") }, 90392355, 2327594276, 2303404690, 2303404687, 2303404684, 2303376132);
            osm.Way(613629145, new[] { ("highway", "secondary"), ("junction", "roundabout"), ("oneway", "yes") }, 2303376133, 2303376126, 2303376116, 2303415932, 2303404662);
            osm.Way(613629149, new[] { ("highway", "secondary"), ("junction", "roundabout"), ("oneway", "yes"), ("ref", "CR E12") }, 2303376132, 2303376131, 2303376117, 2303376129, 2303376121, 2303376122, 2303376123, 2303376133);
            osm.Way(613629152, new[] { ("highway", "secondary"), ("junction", "roundabout"), ("oneway", "yes") }, 2303376128, 2303404666, 2303376114, 2303404670, 2303376132);
            osm.Way(1479387070, new[] { ("highway", "residential"), ("name", "Black Swan Drive") }, 90529098, 90529100, 90529102, 90529104, 90529106, 90503985, 90529108, 90529110, 90529112, 13570822161, 90392399);
            return osm;
        }

        private static async Task<int> ElkGroveRingGetsTheLargestRoundabout()
        {
            SyntheticOsm osm = ElkGroveBlackSwan();
            ImportResult result = await osm.PlanLayersAsync(DetailLevel.Streets, Layer.Roads, Layer.Roundabouts);
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.Roundabouts);
            RoundaboutsPlan plan = result.Plan.Roundabouts ?? throw new Exception("no roundabouts planned");
            Check(plan.Roundabouts.Count == 1 && plan.Roundabouts[0].Size == RoundaboutSize.XL && Distance(plan.Roundabouts[0].Position, osm.At(0, 0)) < 3d,
                "the 24 m Elk Grove ring gets the game's XL roundabout at its centre: " + plan.Roundabouts.FirstOrDefault()?.Position + " " + Describe(layer));
            Check((result.Plan.Roads?.Submissions ?? Array.Empty<RoadSubmission>()).All(s => !s.SourceId.StartsWith("osm:way:6136291", StringComparison.Ordinal) && s.SourceId != "osm:way:221301761"),
                "its ring ways are not built as roads");
            return 2;
        }
        private static async Task<int> SmallRingBecomesOneJunction()
        {
            SyntheticOsm osm = FourArmRing(14d);
            ImportResult result = await osm.PlanAllAsync(null, Layer.Roundabouts);
            RoadsPlan roads = result.Plan.Roads ?? throw new Exception("no roads planned: " + Describe(result.Report.Layers.Single(l => l.Layer == Layer.Roads)));
            RoundaboutsPlan plan = result.Plan.Roundabouts ?? throw new Exception("no roundabouts planned");
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.Roundabouts);

            Check(roads.Submissions.All(s => !new[] { "osm:way:100", "osm:way:101", "osm:way:102", "osm:way:103" }.Contains(s.SourceId)),
                "the ring's short pieces are not built as roads: " + string.Join("; ", roads.Submissions.Select(s => s.SourceId + " " + s)));
            PlannedRoundabout r = plan.Roundabouts.Single();
            Check(Distance(r.Position, osm.At(0, 0)) < 0.5, "the roundabout sits at the ring's centre: " + r.Position);
            Check(r.Arms == 4 && roads.Submissions.Count(s => s.StartEndpoint == r.Endpoint || s.EndEndpoint == r.Endpoint) == 4,
                "the four approach roads meet at the roundabout's junction: " + r.Arms);
            Check(Math.Abs(r.RadiusMetres - 14d) < 1d, "the ring's radius is measured from the data (an octagon of radius 14 m): " + r.RadiusMetres);
            Check(layer.Built == 1 && layer.Entries.Single(e => e.Outcome == Outcome.Built).Feature.Contains("osm:way:100"),
                "the roundabout is reported built: " + Describe(layer));
            return 5;
        }

        private static async Task<int> LargeRingStaysOneWayRoads()
        {
            SyntheticOsm osm = FourArmRing(40d);
            ImportResult result = await osm.PlanAllAsync(null, Layer.Roundabouts);
            RoadsPlan roads = result.Plan.Roads ?? throw new Exception("no roads planned");
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.Roundabouts);
            Check(result.Plan.Roundabouts != null && result.Plan.Roundabouts.Roundabouts.Count == 0 && result.Plan.Roundabouts.KeptAsRings == 1,
                "a 40 m ring gets no roundabout object: " + Describe(layer));
            Check(new[] { "osm:way:100", "osm:way:101", "osm:way:102", "osm:way:103" }.All(id => roads.Submissions.Any(s => s.SourceId == id)),
                "its ring is built as roads, as today");
            Check(layer.Approximated == 1 && layer.Entries.Single().Reason.Contains("larger than the game's largest roundabout"),
                "it is reported approximated with the reason: " + Describe(layer));
            return 3;
        }

        // The largest game roundabout whose ring (centre line) is no larger than the mapped ring's outer
        // edge: a 14 m ring of 16 m roads reaches out to 22 m, so the Large ring (21 m) fits and the XL
        // (25 m) does not; an 8 m ring reaches 16 m, under the Medium ring (17 m), so it stays Small.
        private static async Task<int> LargestRoundaboutTheMappedRingHolds()
        {
            ImportResult fourteen = await FourArmRing(14d).PlanAllAsync(null, Layer.Roundabouts);
            PlannedRoundabout r = (fourteen.Plan.Roundabouts ?? throw new Exception("no roundabouts planned")).Roundabouts.Single();
            LayerReport layer = fourteen.Report.Layers.Single(l => l.Layer == Layer.Roundabouts);
            Check(r.Size == RoundaboutSize.Large, "a free 14 m ring gets the Large roundabout: " + r.Size);
            Check(layer.Entries.Single(e => e.Outcome == Outcome.Built).Reason.Length == 0, "nothing forced it smaller, so the report gives no reason: " + Describe(layer));
            PlannedRoundabout small = (await FourArmRing(8d).PlanAllAsync(null, Layer.Roundabouts)).Plan.Roundabouts!.Roundabouts.Single();
            Check(small.Size == RoundaboutSize.Small, "a free 8 m ring stays Small: " + small.Size);
            return 3;
        }

        // FourArmRing with a road crossing its east approach `at` metres from the centre.
        private static SyntheticOsm CrossedRing(double radius, double at)
        {
            var osm = new SyntheticOsm();
            for (int i = 0; i < 8; i++) osm.Node(10 + i, radius * Math.Cos(i * Math.PI / 4), radius * Math.Sin(i * Math.PI / 4));
            var ring = new[] { ("highway", "tertiary"), ("junction", "roundabout") };
            osm.Way(100, ring, 10, 11, 12).Way(101, ring, 12, 13, 14).Way(102, ring, 14, 15, 16).Way(103, ring, 16, 17, 10);
            osm.Node(1, 300, 0).Node(2, 0, 300).Node(3, -300, 0).Node(4, 0, -300).Node(30, at, 0).Node(31, at, -300).Node(32, at, 300);
            osm.Way(1, "tertiary", 1, 30, 10).Way(2, "tertiary", 2, 12).Way(3, "tertiary", 3, 14).Way(4, "tertiary", 4, 16).Way(7, "tertiary", 31, 30, 32);
            return osm;
        }

        // The game's roundabout is chosen by the ring's size, then stepped down until it keeps
        // clear of the next junction; a ring with a junction right outside it stays a ring.
        private static async Task<int> CloseJunctionStepsTheSizeDown()
        {
            RoundaboutsPlan Planned(ImportResult result) => result.Plan.Roundabouts ?? throw new Exception("no roundabouts planned");
            RoundaboutSize free = Planned(await FourArmRing(22d).PlanAllAsync(null, Layer.Roundabouts)).Roundabouts.Single().Size;
            ImportResult crossed = await CrossedRing(22d, 36d).PlanAllAsync(null, Layer.Roundabouts);
            PlannedRoundabout r = Planned(crossed).Roundabouts.Single();
            Check(free > RoundaboutSize.Small && r.Size < free,
                "a junction 36 m from the centre gets a smaller roundabout than a free ring (" + free + "): " + r.Size);
            string why = crossed.Report.Layers.Single(l => l.Layer == Layer.Roundabouts).Entries.Single(e => e.Outcome == Outcome.Built).Reason;
            Check(why.StartsWith("smaller than the mapped ring holds", StringComparison.Ordinal) && why.Contains("next junction"),
                "the report says the next junction forced the smaller roundabout: " + why);
            Check(r.PrefabCandidates().SequenceEqual(Enumerable.Range(0, (int)r.Size + 1).Reverse().Select(s => ((RoundaboutSize)s) + "Roundabout01")),
                "the Mod tries the planned size, then each smaller one: " + string.Join(", ", r.PrefabCandidates()));
            ImportResult tight = await CrossedRing(14d, 20d).PlanAllAsync(null, Layer.Roundabouts);
            LayerReport layer = tight.Report.Layers.Single(l => l.Layer == Layer.Roundabouts);
            Check(Planned(tight).Roundabouts.Count == 0 && Planned(tight).KeptAsRings == 1
                && layer.Entries.Single().Outcome == Outcome.Approximated && layer.Entries.Single().Reason.Contains("no game roundabout fits"),
                "a junction right outside the ring keeps it a ring of one-way roads: " + Describe(layer));
            Check(new[] { "osm:way:100", "osm:way:101", "osm:way:102", "osm:way:103" }.All(id => (tight.Plan.Roads?.Submissions ?? Array.Empty<RoadSubmission>()).Any(s => s.SourceId == id)),
                "its ring is built as roads");
            return 5;
        }

        // FourArmRing(14) whose east road reaches the ring through `bend` and then `far`.
        private static SyntheticOsm BentRing(RoadPoint bend, RoadPoint far)
        {
            var osm = new SyntheticOsm();
            for (int i = 0; i < 8; i++) osm.Node(10 + i, 14 * Math.Cos(i * Math.PI / 4), 14 * Math.Sin(i * Math.PI / 4));
            var ring = new[] { ("highway", "tertiary"), ("junction", "roundabout") };
            osm.Way(100, ring, 10, 11, 12).Way(101, ring, 12, 13, 14).Way(102, ring, 14, 15, 16).Way(103, ring, 16, 17, 10);
            osm.Node(1, far.X, far.Z).Node(2, 0, 300).Node(3, -300, 0).Node(4, 0, -300).Node(41, bend.X, bend.Z);
            osm.Way(1, "tertiary", 1, 41, 10).Way(2, "tertiary", 2, 12).Way(3, "tertiary", 3, 14).Way(4, "tertiary", 4, 16);
            return osm;
        }

        // The game trims every road at a roundabout to its ring: an approach road that swings in to the
        // ring is led straight out from the centre past the ring, and one that turns sharply just
        // past there keeps the ring.
        private static async Task<int> ApproachRoadsLeaveStraight()
        {
            ImportResult swung = await BentRing(new RoadPoint(22, 8), new RoadPoint(300, 0)).PlanAllAsync(null, Layer.Roundabouts);
            RoadsPlan roads = swung.Plan.Roads ?? throw new Exception("no roads planned");
            PlannedRoundabout r = (swung.Plan.Roundabouts ?? throw new Exception("no roundabouts planned")).Roundabouts.Single();
            RoadSubmission east = roads.Submissions.Single(s => s.SourceId == "osm:way:1" && (s.StartEndpoint == r.Endpoint || s.EndEndpoint == r.Endpoint));
            RoadPoint far = east.StartEndpoint == r.Endpoint ? east.End : east.Start;
            Check(Distance(far, r.Position) > 100d && new[] { east.Control1, east.Control2 }.All(c => Math.Abs(c.Z - r.Position.Z) < 2d),
                "the east road runs straight from the centre, not through its vertex 23 m out: " + east.Start + " " + east.Control1 + " " + east.Control2 + " " + east.End);
            ImportResult turned = await BentRing(new RoadPoint(40, 0), new RoadPoint(40, 300)).PlanAllAsync(null, Layer.Roundabouts);
            LayerReport layer = turned.Report.Layers.Single(l => l.Layer == Layer.Roundabouts);
            Check(turned.Plan.Roundabouts!.Roundabouts.Count == 0 && layer.Entries.Single().Outcome == Outcome.Approximated && layer.Entries.Single().Reason.Contains("turns 90 degrees"),
                "a road turning sharply 40 m from the centre keeps the ring: " + Describe(layer));
            return 2;
        }

        // FourArmRing(14) whose east road is two one-way carriageways leaving the ring at its
        // north-east and south-east nodes and running on top of each other from 40 m out.
        private static async Task<int> CarriagewaysOnTopOfEachOtherKeepTheRing()
        {
            var osm = new SyntheticOsm();
            for (int i = 0; i < 8; i++) osm.Node(10 + i, 14 * Math.Cos(i * Math.PI / 4), 14 * Math.Sin(i * Math.PI / 4));
            var ring = new[] { ("highway", "tertiary"), ("junction", "roundabout") };
            osm.Way(100, ring, 10, 11, 12).Way(101, ring, 12, 13, 14).Way(102, ring, 14, 15, 16).Way(103, ring, 16, 17, 10);
            osm.Node(2, 0, 300).Node(3, -300, 0).Node(4, 0, -300).Node(30, 40, 0.4).Node(31, 300, 2).Node(32, 40, -0.4).Node(33, 300, -2);
            var oneWay = new[] { ("highway", "tertiary"), ("oneway", "yes") };
            osm.Way(5, oneWay, 11, 30, 31).Way(6, oneWay, 33, 32, 17).Way(2, "tertiary", 2, 12).Way(3, "tertiary", 3, 14).Way(4, "tertiary", 4, 16);
            ImportResult result = await osm.PlanAllAsync(null, Layer.Roundabouts);
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.Roundabouts);
            Check(result.Plan.Roundabouts!.Roundabouts.Count == 0 && layer.Entries.Single().Outcome == Outcome.Approximated && layer.Entries.Single().Reason.Contains("too close together"),
                "an in and an out carriageway on top of each other where the straight approach ends keep the ring: " + Describe(layer));
            return 1;
        }

        // The roads the 37fab55a Davis run planned at two collapsed rings (its OpenStreetMap download of
        // 2026-05-31). Campbell Road / Hutchison Drive: Hutchison Drive's two one-way carriageways
        // (Alley Oneway, 8 m) leave the centre 16 degrees apart and still lie on top of each other where
        // the game's ring cuts them; the game refused that roundabout as an invalid shape. Cannery
        // Avenue, whose carriageways overlap too, was placed (Medium). The game's outline at a
        // roundabout node folds at Campbell Road only, so only that one gets no roundabout.
        private static int CarriagewaysFoldingAtTheRingGetNoRoundabout()
        {
            const string campbell = "osm:node:1152921507726509912:family:road", cannery = "osm:node:1152921508565822013:family:road";
            RoadPoint P(double x, double z) => new RoadPoint(x, z);
            RoadSubmission Piece(string centre, string way, string prefab, string from, string to, RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d)
            {
                string Id(string e) => e == "C" ? centre : "osm:node:" + e + ":family:road";
                return new RoadSubmission("road osm:way:" + way, "osm:way:" + way, "osm:way:" + way + ":part:" + from + "-" + to, "RoadPrefab:" + prefab, Id(from), Id(to), a, b, c, d);
            }
            RoadSubmission[] roads =
            {
                Piece(campbell, "306945661", "Small Road", "1093662520", "C", P(-2718.333, -780.736), P(-2718.64, -817.882), P(-2719.042, -854.978), P(-2722.301, -891.982)),
                Piece(campbell, "306945663", "Alley Oneway", "95707123", "C", P(-2574.268, -888.462), P(-2624.586, -886.558), P(-2672.574, -885.835), P(-2722.301, -891.982)),
                Piece(campbell, "390553678", "Alley Oneway", "C", "95704194", P(-2722.301, -891.982), P(-2675.033, -900.342), P(-2636.065, -900.579), P(-2587.141, -901.79)),
                Piece(campbell, "390553666", "Small Road", "C", "3119663016", P(-2722.301, -891.982), P(-2789.692, -886.041), P(-2763.255, -883.702), P(-2801.873, -889.185)),
                Piece(campbell, "306945661", "Small Road", "1152921507726509907", "1093662520", P(-2714.677, -620.157), P(-2717.72, -673.619), P(-2717.615, -727.193), P(-2718.333, -780.736)),
                Piece(campbell, "94066864", "Small Road", "1093662520", "1228853566", P(-2718.333, -780.736), P(-2687.476, -780.913), P(-2650.754, -781.874), P(-2619.92, -782.458)),
                Piece(campbell, "986182339", "Highway Oneway - 3 lanes", "3937107128", "95707123", P(-2569.884, -837.622), P(-2572.892, -854.508), P(-2574.013, -871.334), P(-2574.268, -888.462)),
                Piece(campbell, "617922205", "Small Road", "95707123", "95704196", P(-2574.268, -888.462), P(-2567.871, -890.843), P(-2561.473, -893.225), P(-2555.076, -895.606)),
                Piece(campbell, "1109955406", "Small Road Oneway - 1 lane", "95704194", "95707123", P(-2587.141, -901.79), P(-2582.85, -897.347), P(-2578.559, -892.905), P(-2574.268, -888.462)),
                Piece(campbell, "51965300", "Small Road", "3119663016", "662713153", P(-2801.873, -889.185), P(-2825.713, -888.849), P(-2816.405, -888.985), P(-2829.799, -888.787)),
                Piece(cannery, "346375389", "Small Road", "C", "9156789001", P(146.329, 1969.644), P(144.977, 1982.539), P(144.561, 1995.566), P(142.275, 2008.329)),
                Piece(cannery, "392707720", "Small Road", "C", "9156789683", P(146.329, 1969.644), P(127.937, 1966.046), P(110.437, 1960.488), P(92.239, 1955.733)),
                Piece(cannery, "1344436753", "Small Road Oneway - 1 lane", "C", "3958975017", P(146.329, 1969.644), P(152.169, 1925.133), P(148.347, 1942.433), P(154.644, 1917.147)),
                Piece(cannery, "1344436754", "Small Road Oneway - 1 lane", "9156789703", "C", P(164.998, 1907.734), P(156.67, 1947.022), P(162.461, 1926.26), P(146.329, 1969.644)),
                Piece(cannery, "392707722", "Alley", "C", "9156789705", P(146.329, 1969.644), P(159.611, 1972.847), P(175.795, 1971.084), P(185.104, 1981.088)),
                Piece(cannery, "392707724", "Small Road", "9156789001", "3529171977", P(142.275, 2008.329), P(133.953, 2019.536), P(133.161, 2034.384), P(129.732, 2047.858)),
                Piece(cannery, "346375391", "Small Road", "3529171967", "9156789683", P(-9.16, 1930.356), P(24.639, 1938.815), P(58.439, 1947.274), P(92.239, 1955.733)),
                Piece(cannery, "392707715", "Alley Oneway", "3958975017", "2581501102", P(154.644, 1917.147), P(165.392, 1870.429), P(164.186, 1821.44), P(163.711, 1773.826)),
                Piece(cannery, "346375388", "Alley Oneway", "2581501112", "9156789703", P(170.335, 1773.871), P(170.619, 1817.733), P(174.2, 1864.258), P(164.998, 1907.734)),
            };
            var sources = new[]
            {
                new RoundaboutSource("osm:way:390553679", RoundaboutKind.Ring, P(-2722.301, -891.982), 17.5, new[] { "osm:way:390553679" }, new[] { "Campbell Road", "Hutchison Drive" },
                    RoundaboutHandling.Collapsed, "", "osm:node:1152921507726509912:", 4, RoundaboutSize.XL, 16d),
                new RoundaboutSource("osm:way:392707719", RoundaboutKind.Ring, P(146.329, 1969.644), 16.4, new[] { "osm:way:392707719" }, new[] { "Cannery Avenue" },
                    RoundaboutHandling.Collapsed, "", "osm:node:1152921508565822013:", 5, RoundaboutSize.Medium, 16d),
            };
            var report = new List<ReportEntry>();
            RoundaboutsPlan plan = RoundaboutsLayer.Attach(new RoadsPlan(roads), sources, RoadsLayerTests.FixtureCatalogue(), 1d, report);
            Check(plan.Roundabouts.Count == 1 && plan.Roundabouts[0].Source == "osm:way:392707719" && plan.Roundabouts[0].Size == RoundaboutSize.Medium,
                "Cannery Avenue keeps its Medium roundabout and Campbell Road gets none: " + string.Join("; ", plan.Roundabouts.Select(r => r.Source + " " + r.Size)));
            ReportEntry why = report.Single(e => e.Feature.Contains("osm:way:390553679"));
            Check(why.Outcome == Outcome.Approximated && why.Reason.Contains("fold"),
                "the report says the game would fold the outline where the roads meet its ring: " + why.Outcome + " " + why.Reason);
            return 2;
        }
        // The ring of FourArmRing with its west road split 80 m out into two one-way carriageways
        // round a splitter island: in to the ring's south-west node, out from its north-west node.
        private static async Task<int> DividedApproachJoinsAsOneRoad()
        {
            var osm = new SyntheticOsm();
            for (int i = 0; i < 8; i++) osm.Node(10 + i, 14 * Math.Cos(i * Math.PI / 4), 14 * Math.Sin(i * Math.PI / 4));
            var ring = new[] { ("highway", "tertiary"), ("junction", "roundabout") };
            osm.Way(100, ring, 10, 11, 12).Way(101, ring, 12, 13, 14).Way(102, ring, 14, 15, 16).Way(103, ring, 16, 17, 10);
            osm.Node(1, 300, 0).Node(2, 0, 300).Node(3, -300, 0).Node(4, 0, -300).Node(5, -80, 0).Node(20, -40, -6).Node(21, -40, 6);
            osm.Way(1, "tertiary", 1, 10).Way(2, "tertiary", 2, 12).Way(3, "tertiary", 3, 5).Way(4, "tertiary", 4, 16);
            var oneWay = new[] { ("highway", "tertiary"), ("oneway", "yes") };
            osm.Way(5, oneWay, 5, 20, 15).Way(6, oneWay, 13, 21, 5);
            ImportResult result = await osm.PlanAllAsync(null, Layer.Roundabouts);
            RoadsPlan roads = result.Plan.Roads ?? throw new Exception("no roads planned");
            PlannedRoundabout r = (result.Plan.Roundabouts ?? throw new Exception("no roundabouts planned")).Roundabouts.Single();
            LayerReport roadsReport = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(r.Arms == 4, "the two carriageways of the west approach meet the roundabout as one road: " + r.Arms + " arms");
            Check(roads.Submissions.Count(s => s.SourceId == "osm:way:5") >= 1 && roads.Submissions.All(s => s.SourceId != "osm:way:6"),
                "one carriageway is built two-way and the other is not built");
            Check(roadsReport.Entries.Any(e => e.Outcome == Outcome.Approximated && e.Feature.Contains("osm:way:6") && e.Reason.Contains("divided approach")),
                "the carriageway left out says it was joined with the other: " + Describe(roadsReport));
            return 3;
        }

        // A crossroads of two tertiary roads with a mini-roundabout on the crossing node.
        private static async Task<int> MiniRoundaboutOnItsJunction()
        {
            var osm = new SyntheticOsm()
                .Node(1, -300, 0).Node(2, 300, 0).Node(3, 0, -300).Node(4, 0, 300).Node(5, 0, 0, ("highway", "mini_roundabout"))
                .Way(1, "tertiary", 1, 5, 2).Way(2, "tertiary", 3, 5, 4);
            ImportResult result = await osm.PlanAllAsync(null, Layer.Roundabouts);
            PlannedRoundabout r = (result.Plan.Roundabouts ?? throw new Exception("no roundabouts planned")).Roundabouts.Single();
            Check(r.Kind == RoundaboutKind.Mini && r.Size == RoundaboutSize.Small && r.Arms == 4 && r.Source == "osm:node:5",
                "a mini-roundabout is the game's smallest roundabout on its junction: " + r.Kind + " " + r.Size + " " + r.Arms);
            Check(r.PrefabCandidates()[0] == "SmallRoundabout01", "the smallest one first: " + string.Join(", ", r.PrefabCandidates()));
            return 2;
        }

        private static async Task<int> RoundaboutsNeedTheRoadsLayer()
        {
            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Roundabouts }, TestPlaces.Davis.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, new NoSourceData(), null, CancellationToken.None);
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.Roundabouts);
            Check(result.Plan.Roundabouts == null && layer.Skipped == 1 && layer.Entries.Single().Reason.Contains("Roads Layer"),
                "roundabouts without the Roads Layer are skipped with a reason: " + Describe(layer));
            List<Layer> order = ImportPlan.ApplyOrder.ToList();
            Check(order.IndexOf(Layer.Roads) < order.IndexOf(Layer.Roundabouts) && order.IndexOf(Layer.Roundabouts) < order.IndexOf(Layer.RoadNames),
                "roundabouts are placed after the roads and before road names: " + string.Join(", ", ImportPlan.ApplyOrder));
            return 2;
        }

        private static async Task<int> Davis()
        {
            TestPlace place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            ImportResult result = await Plan(place, recorded);
            ImportResult again = await Plan(place, recorded);
            RoadsPlan roads = result.Plan.Roads ?? throw new Exception("Davis roads were not planned");
            RoundaboutsPlan plan = result.Plan.Roundabouts ?? throw new Exception("Davis roundabouts were not planned");
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.Roundabouts);
            string counts = Counts(place, result);
            Console.WriteLine("  " + counts);
            Check(layer.Entries.All(e => !e.Reason.StartsWith("a plain junction: the next junction", StringComparison.Ordinal)),
                "a ring the planned roads leave no room for is planned again as a ring, not left a plain junction: " + Describe(layer));
            Check(plan.Count(RoundaboutKind.Ring) >= 5, "Davis has several small roundabouts built as the game's roundabouts: " + counts);
            Check(roads.RoundaboutSources.Count == layer.Entries.Sum(e => e.Count), "every mapped roundabout is built, approximated or skipped: " + counts);
            var collapsed = new HashSet<string>(roads.RoundaboutSources.Where(s => s.Handling == RoundaboutHandling.Collapsed)
                .SelectMany(s => s.Roads).Where(id => roads.RoundaboutSources.Any(r => r.SourceId == id)), StringComparer.Ordinal);
            Check(roads.Submissions.All(s => !collapsed.Contains(s.SourceId)), "no ring of a roundabout built as one junction is built as roads");
            Check(plan.Roundabouts.All(r => r.Arms >= 2 && r.Arms == roads.Submissions.Count(s => s.StartEndpoint == r.Endpoint || s.EndEndpoint == r.Endpoint)),
                "every roundabout sits on a junction of its approach roads");
            Check(plan.Roundabouts.Select(r => r.Endpoint).Distinct().Count() == plan.Roundabouts.Count, "one roundabout per junction");
            // The ten the game placed in the 46ec940a run, with the size each had then: still planned, never smaller.
            var placed = new (string Way, RoundaboutSize Size)[]
            {
                ("1066331929", RoundaboutSize.Small), ("1066331939", RoundaboutSize.Small), ("1092546551", RoundaboutSize.Small), ("145130809", RoundaboutSize.Small),
                ("232194558", RoundaboutSize.Small), ("252076576", RoundaboutSize.Small), ("306945668", RoundaboutSize.Medium), ("390357737", RoundaboutSize.Small),
                ("390504548", RoundaboutSize.Small), ("617726769", RoundaboutSize.Medium)
            };
            foreach ((string way, RoundaboutSize size) in placed)
            {
                PlannedRoundabout? r = plan.Roundabouts.FirstOrDefault(p => p.Source == "osm:way:" + way);
                Check(r != null && r.Size >= size, "the roundabout the game placed at way " + way + " is still planned, " + size + " or larger: " + (r?.Size.ToString() ?? "not planned"));
            }
            Check(plan.Roundabouts.Single(r => r.Source == "osm:way:306945668").Size == RoundaboutSize.XL,
                "Hutchison Drive / Sage Street (a 17.6 m ring) gets the game's XL roundabout: " + counts);
            Check(string.Join("\n", layer.Entries.Select(Text)) == string.Join("\n", again.Report.Layers.Single(l => l.Layer == Layer.Roundabouts).Entries.Select(Text))
                && plan.Roundabouts.Select(r => r.Endpoint).SequenceEqual(again.Plan.Roundabouts!.Roundabouts.Select(r => r.Endpoint)),
                "planning Davis twice gives the same roundabouts and report");
            var context = Geometry.MapCoordinateContext.CreateSquare(new Geodesy.Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);
            foreach (PlannedRoundabout r in plan.Roundabouts.Where(r => r.Kind == RoundaboutKind.Ring).OrderByDescending(r => r.Arms).ThenBy(r => r.Source, StringComparer.Ordinal).Take(4))
            {
                Geodesy.Wgs84Coordinate c = context.CS2ToReal(new Geometry.Cs2HorizontalCoordinate(r.Position.X, r.Position.Z));
                Console.WriteLine("  in-game check: " + r.Feature + ", " + r.Arms + " arms, radius " + r.RadiusMetres.ToString("0.0", CultureInfo.InvariantCulture)
                    + " m at " + c.LatitudeDegrees.ToString("0.00000", CultureInfo.InvariantCulture) + "," + c.LongitudeDegrees.ToString("0.00000", CultureInfo.InvariantCulture));
            }
            return 9;
        }

        // The owner's Elk Grove run (2026-11-14) fell back to map tiles, which do not mark roundabouts, and
        // built the Elk Grove Boulevard / Black Swan Drive ring as plain streets. Found by its shape,
        // it gets the game's roundabout at its centre (the recording is centred on it).
        private static async Task<int> ElkGroveFromTiles()
        {
            TestPlace place = TestPlaces.ElkGrove;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            ImportResult result = await Plan(place, recorded, RoadSource.MapTiles);
            Console.WriteLine("  " + Counts(place, result));
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.Roundabouts);
            RoundaboutsPlan plan = result.Plan.Roundabouts ?? throw new Exception("no roundabouts planned: " + Describe(layer));
            PlannedRoundabout? ring = plan.Roundabouts.FirstOrDefault(r => r.Kind == RoundaboutKind.Ring && Distance(r.Position, new RoadPoint(0, 0)) < 8d);
            Check(ring != null && ring.Size == RoundaboutSize.XL, "the Elk Grove Boulevard / Black Swan Drive ring from tiles gets the game's XL roundabout at its centre: " + Describe(layer));
            Check(Math.Abs(ring!.RadiusMetres - 24d) < 3d && ring.Arms >= 4, "its ring is measured from the tiles (about 24 m) and its four roads meet it: " + ring.RadiusMetres + " m, " + ring.Arms + " arms");
            return 2;
        }

        // A place from tiles against the same place from OpenStreetMap: every ring the tiles' shapes
        // give is a mapped roundabout (none is a city block or a loop); in Davis most mapped rings are found.
        private static async Task<int> RingsFromTiles(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            ImportResult osm = await Plan(place, recorded);
            ImportResult tiles = await Plan(place, recorded, RoadSource.MapTiles);
            Console.WriteLine("  from tiles: " + Counts(place, tiles));
            List<RoundaboutSource> mapped = (osm.Plan.Roads?.RoundaboutSources ?? Array.Empty<RoundaboutSource>()).Where(s => s.Kind == RoundaboutKind.Ring && s.Handling != RoundaboutHandling.Skipped).ToList();
            List<RoundaboutSource> found = (tiles.Plan.Roads?.RoundaboutSources ?? Array.Empty<RoundaboutSource>()).Where(s => s.Kind == RoundaboutKind.Ring && s.Handling != RoundaboutHandling.Skipped).ToList();
            // Roundabouts mapped as a plain one-way loop, without junction=roundabout (checked on openstreetmap.org, 2026-11-14).
            var untagged = new[] { new RoadPoint(1420, -3459) /* San Francisco: McKinnon Avenue / Barneveld Avenue / Loomis Street, way 1348304111 */ };
            var anyMapped = (osm.Plan.Roads?.RoundaboutSources ?? Array.Empty<RoundaboutSource>()).Where(s => s.Kind == RoundaboutKind.Ring).ToList();
            List<RoundaboutSource> wrong = found.Where(f => !anyMapped.Any(m => Distance(m.Centre, f.Centre) < 15d)
                && !(place == TestPlaces.SanFrancisco && untagged.Any(u => Distance(u, f.Centre) < 15d))).ToList();
            int hits = mapped.Count(m => found.Any(f => Distance(m.Centre, f.Centre) < 15d));
            Console.WriteLine("  " + place.Name + " rings: " + mapped.Count + " mapped, " + found.Count + " found from tiles, " + hits + " of the mapped found");
            Check(wrong.Count == 0, place.Name + ": every ring found in the tiles is a mapped roundabout: " + string.Join("; ", wrong.Select(w => w.SourceId + " r " + w.RadiusMetres.ToString("0", CultureInfo.InvariantCulture) + " at " + w.Centre)));
            if (place != TestPlaces.Davis) return 1;
            Check(hits * 3 >= mapped.Count * 2, "two thirds or more of the mapped Davis rings are found in the tiles: " + hits + " of " + mapped.Count);
            return 2;
        }

        // Every mapped roundabout of a recorded place ends in the report, once.
        private static async Task<int> EveryRoundaboutIsReported(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            ImportResult result = await Plan(place, recorded);
            Console.WriteLine("  " + Counts(place, result));
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.Roundabouts);
            RoadsPlan? roads = result.Plan.Roads;
            Check(roads != null && roads.RoundaboutSources.Count == layer.Entries.Sum(e => e.Count), place.Name + ": every mapped roundabout is built, approximated or skipped: " + Describe(layer));
            return 1;
        }

        private static string Counts(TestPlace place, ImportResult result)
        {
            LayerReport layer = result.Report.Layers.Single(l => l.Layer == Layer.Roundabouts);
            IReadOnlyList<RoundaboutSource> sources = result.Plan.Roads?.RoundaboutSources ?? Array.Empty<RoundaboutSource>();
            RoundaboutsPlan? plan = result.Plan.Roundabouts;
            var kept = layer.Entries.Where(e => e.Outcome == Outcome.Approximated).GroupBy(e => e.Reason.Contains("larger than") ? "too large" : e.Reason.Contains("close together") ? "arms too wide"
                : e.Reason.Contains("bridge") ? "bridge or tunnel" : e.Reason.Contains("not one closed") ? "ring not closed" : e.Reason.Contains("edge") ? "map edge" : e.Reason.Contains("Detail") ? "partly left out"
                : e.Reason.Contains("more than") ? "too many arms" : e.Reason.Contains("across") ? "road across" : e.Reason.Contains("one road") || e.Reason.Contains("no road") ? "under two arms" : e.Reason);
            return place.Name + " roundabouts: " + sources.Count(s => s.Kind == RoundaboutKind.Ring) + " rings and " + sources.Count(s => s.Kind == RoundaboutKind.Mini) + " mini mapped; "
                + (plan == null ? "none planned" : plan.Count(RoundaboutKind.Ring) + " rings and " + plan.Count(RoundaboutKind.Mini) + " mini as the game's roundabouts ("
                    + string.Join(", ", plan.Roundabouts.GroupBy(r => r.Size).OrderBy(g => g.Key).Select(g => g.Count() + " " + g.Key)) + ")")
                + "; report " + layer.Built + " built, " + layer.Approximated + " approximated (" + string.Join(", ", kept.Select(g => g.Count() + " " + g.Key)) + "), "
                + layer.Skipped + " skipped (" + string.Join("; ", layer.Entries.Where(e => e.Outcome == Outcome.Skipped).Select(e => e.Count + " " + e.Feature + ": " + e.Reason)) + ")"
                + "; ring radii " + string.Join(" ", sources.Where(s => s.Kind == RoundaboutKind.Ring && s.Handling != RoundaboutHandling.Skipped).Select(s => s.RadiusMetres).OrderBy(x => x)
                    .Select(x => x.ToString("0", CultureInfo.InvariantCulture)));
        }

        private static Task<ImportResult> Plan(TestPlace place, ISourceData recorded, RoadSource? road = null) =>
            ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Roads, Layer.Roundabouts }, place.MapSizeMetres)
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                ForceRoadSource = road,
                RoadRetryPause = TimeSpan.Zero
            }, recorded, null, CancellationToken.None);

        private static string Text(ReportEntry e) => e.Outcome + "|" + e.Feature + "|" + e.Reason + "|" + e.Count;

        private sealed class NoSourceData : ISourceData
        {
            public Task<SourceResponse> FetchAsync(WorldEngine.Core.Providers.Networking.DownloadRequestSpec request, CancellationToken token) =>
                Task.FromResult(SourceResponse.Failed(null, "network unreachable"));
        }

        private static string Describe(LayerReport report) => string.Join("; ", report.Entries.Select(e => e.Outcome + " " + e.Feature + ": " + e.Reason))
            + " | " + string.Join("; ", report.Notes);

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
