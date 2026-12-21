using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Transport;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Tunnels in the Roads Layer (ticket #56), through the plan seam: tunnel pieces come out
    /// lowered under the ground, water and roads above them, sharing no node with the roads above,
    /// with portal ramps on the approach roads that meet the surface network at ground level; a
    /// tunnel that cannot descend in time is left out with its reason; every source tunnel is in the report.
    /// </summary>
    internal static class TunnelsTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await AShortUnderpassKeepsItsLevel();
            checks += await IstanbulUnderpass();
            checks += await UnbuiltTunnelsAreListedWithTheirMappedEnds();
            checks += await ARefusedTunnelIsListedWithItsMappedEnds();
            checks += await ATaggedMotorwayTunnelKeepsAnUndergroundBodyOnFlatGround();
            checks += await ARoadUnderARoadSharesNoNodeAndKeepsItsDepth();
            checks += await ALowerLayerTunnelPassesUnderTheTunnelAboveIt();
            checks += await ATunnelThroughAHillKeepsItsCoverAlongItsLength();
            checks += await ATunnelTooSteepAtItsGradeIsPlannedSteeper();
            checks += await AJoinedTunnelNetworkLosesOnlyTheLegThatCannotReachTheSurface();
            checks += await ATunnelOffABridgeJoinsItAtItsLevel();
            checks += await ACoveredRoadOnAPositiveLayerIsRaised();
            checks += await ATunnelUnderABridgeOnlyStaysUnderTheGround();
            checks += await ATunnelRampsDownTheBridgeRampItContinues();
            checks += await ABridgeRampEndsOnTheGroundWhereItsTunnelIsLeftOut();
            checks += await EveryTunnelIsAccountedFor(TestPlaces.Innsbruck, "Innsbruck");
            checks += await EveryTunnelIsAccountedFor(TestPlaces.SanFrancisco, "San Francisco");
            checks += await EveryTunnelIsAccountedFor(TestPlaces.Davis, "Davis");
            Console.WriteLine("Tunnels tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> AShortUnderpassKeepsItsLevel()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -220, 0).Node(2, -7, 0).Node(3, 7, 0).Node(4, 220, 0)
                .Node(5, 0, -100).Node(6, 0, 100)
                .Way(10, "tertiary", 1, 2)
                .Way(11, new[] { ("highway", "tertiary"), ("tunnel", "yes"), ("layer", "-1") }, 2, 3)
                .Way(12, "tertiary", 3, 4)
                .Way(20, "tertiary", 5, 6);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            var tunnel = plan!.Submissions.SingleOrDefault(s => s.SourceId == "osm:way:11");
            Check(tunnel != null && tunnel.Level == -1 && tunnel.Crossings.Any(c => c.ClearanceMetres >= Tunnels.DepthMetres - 0.01),
                "a short tunnel keeps its mapped depth under the surface street: " + string.Join(", ", report.Entries.Select(e => e.Reason)));
            Check(report.Entries.Any(e => e.Reason.Contains("moving a portal")), "the portal adjustment is reported");
            return 2;
        }

        private static async Task<int> UnbuiltTunnelsAreListedWithTheirMappedEnds()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -120, 0).Node(2, 120, 0).Node(3, 0, 0).Node(4, 4, 0)
                .Way(10, new[] { ("highway", "service"), ("tunnel", "yes"), ("name", "Mill Tunnel") }, 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("tunnel", "yes"), ("name", "Short Tunnel") }, 3, 4);
            ImportResult result = await osm.PlanLayersAsync(DetailLevel.MainRoads, Layer.Roads);
            var entries = Entries(result.Report.Layers.Single(l => l.Layer == Layer.Roads));
            Check(entries.TryGetValue(10, out ReportEntry? filtered) && filtered.Outcome == Outcome.Skipped
                && filtered.Feature.Contains("Mill Tunnel") && filtered.Reason.Contains("Detail level"),
                "a mapped road tunnel left out by the Detail level is listed individually");
            Check(entries.TryGetValue(11, out ReportEntry? shortTunnel) && shortTunnel.Outcome == Outcome.Skipped
                && shortTunnel.Reason.Contains("shorter") && shortTunnel.Reason.Contains("mapped ends are at 45.000000, 7.000000 and 45.000000, 7.000051"),
                "a road tunnel that is too short names the reason and both mapped ends for manual placement");
            return 2;
        }

        private static async Task<int> ARefusedTunnelIsListedWithItsMappedEnds()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -700, 0).Node(2, -100, 0).Node(3, 100, 0).Node(4, 700, 0)
                .Node(5, 0, -800).Node(6, 0, 800).Node(7, -90, 0)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("tunnel", "yes") }, 7, 3)
                .Way(12, "primary", 3, 4)
                .Way(13, new[] { ("highway", "primary"), ("tunnel", "yes"), ("name", "Short Portal") }, 2, 7)
                .Way(20, "primary", 5, 6);
            ImportResult result = await osm.PlanLayersAsync(DetailLevel.MainRoads, Layer.Roads);
            RoadsPlan plan = result.Plan.Roads!;
            RoadSubmission[] pieces = plan.Submissions.Where(s => s.SourceId == "osm:way:11").ToArray();
            Check(pieces.Length > 0, "the test has a planned tunnel to refuse");
            ImportReport report = result.Report.WithRoadsRefused(plan, pieces.Select(s => new RoadRefusal(s, "the game refused the tunnel: invalid shape")));
            var outcomes = Entries(report.Layers.Single(l => l.Layer == Layer.Roads));
            ReportEntry entry = outcomes[11];
            Check(entry.Outcome == Outcome.Skipped && entry.Reason.Contains("invalid shape")
                && entry.Reason.Contains("mapped ends are at"), "a wholly refused tunnel keeps the game's reason and lists both mapped ends: " + entry.Reason);
            Check(outcomes[13].Outcome == Outcome.Skipped && outcomes[13].Reason.Contains("mapped ends are at")
                && outcomes[13].Reason.Contains("invalid shape"), "the lost short portal reports the refusal of the tunnel carrying it: " + outcomes[13].Reason);
            return 3;
        }

        private static async Task<int> ATaggedMotorwayTunnelKeepsAnUndergroundBodyOnFlatGround()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -900, 0).Node(2, -350, 0).Node(3, 350, 0).Node(4, 900, 0)
                .Way(10, "motorway", 1, 2)
                .Way(11, new[] { ("highway", "motorway"), ("tunnel", "yes"), ("name", "Flat Tunnel") }, 2, 3)
                .Way(12, "motorway", 3, 4);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            RoadSubmission[] tube = plan!.Submissions.Where(s => s.SourceId == "osm:way:11").ToArray();
            Check(tube.Any(s => s.Level < 0 && Math.Max(s.StartHeightMetres, s.EndHeightMetres) <= -Tunnels.DepthMetres + 0.01),
                "a motorway mapped as a tunnel on flat terrain has an underground body");
            var ground = new HashSet<string>(plan.Submissions.Where(s => s.SourceId != "osm:way:11" && s.Level == 0)
                .SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }));
            Check(tube.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).Distinct().Count(ground.Contains) == 2,
                "the underground profile leaves both mapped motorway portals connected");
            Check(tube.All(s => Math.Abs(s.EndHeightMetres - s.StartHeightMetres) <= Bridges.MotorwayGrade * Length(s) + 1e-6),
                "the motorway retains its grade limit");
            ReportEntry entry = Entries(report)[11];
            Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains("12.5 m"),
                "the added tunnel depth is accounted for in the report: " + entry.Reason);
            return 4;
        }

        /// <summary>
        /// An east-west primary road dips into a 200 m tunnel under a north-south street on flat
        /// ground. The tunnel is planned the tunnel depth under the street and under the ground, shares no
        /// node with the street, and its portals ramp down the approach roads (at 8%, about 160 m),
        /// which meet the rest of the network at ground level. The street stays at ground level.
        /// </summary>
        private static async Task<int> ARoadUnderARoadSharesNoNodeAndKeepsItsDepth()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -700, 0).Node(2, -100, 0).Node(3, 100, 0).Node(4, 700, 0)
                .Node(5, 0, -800).Node(6, 0, 800)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("tunnel", "yes"), ("layer", "-1") }, 2, 3)
                .Way(12, "primary", 3, 4)
                .Way(20, "primary", 5, 6);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned");
            Check(plan!.TunnelsPlanned == 1 && plan.TunnelsSkipped == 0, "the tunnel is planned: " + plan.TunnelsPlanned + " planned, " + plan.TunnelsSkipped + " skipped; "
                + string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Reason)));
            RoadSubmission[] tunnel = plan.Submissions.Where(s => s.SourceId == "osm:way:11").ToArray();
            Check(tunnel.Length > 0 && tunnel.All(s => s.Level == -1), "the tunnel is handed over on level -1");
            ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:11 ", StringComparison.Ordinal));
            Check(entry.Outcome == Outcome.Built, "the tunnel is reported built: " + entry.Outcome + " " + entry.Reason);

            // Under the street with the tunnel depth, sharing no node with it.
            RoadCrossing[] under = tunnel.SelectMany(s => s.Crossings).Where(c => c.BeneathFeature.StartsWith("road osm:way:20 ", StringComparison.Ordinal)).ToArray();
            Check(under.Length == 1 && under[0].DeckHeightMetres < under[0].BeneathHeightMetres && under[0].ClearanceMetres >= Tunnels.DepthMetres - 0.01,
                "the tunnel passes once under the street, " + Tunnels.DepthMetres + " m below it: " + string.Join(", ", under.Select(Describe)));
            var street = plan.Submissions.Where(s => s.SourceId == "osm:way:20").ToArray();
            var others = new HashSet<string>(plan.Submissions.Where(s => s.SourceId != "osm:way:20").SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }));
            Check(street.Length > 0 && street.All(s => s.Level == 0 && !others.Contains(s.StartEndpoint) && !others.Contains(s.EndEndpoint)), "the street above stays at ground level and joins no other road");

            // The tunnel keeps its depth along its whole length (flat ground at 0 without a terrain).
            Check(KeepsCover(tunnel, (x, z) => 0d, out string cover), "the tunnel stays under the ground along its length: " + cover);
            // Portal ramps: the approach roads descend to it and meet the ground roads at ground level.
            foreach (long id in new long[] { 10, 12 })
            {
                ReportEntry approach = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:" + id + " ", StringComparison.Ordinal));
                Check(approach.Outcome == Outcome.Approximated && approach.Reason.Contains(Tunnels.RampReason) && plan.Submissions.Any(s => s.SourceId == "osm:way:" + id && s.Level == -1),
                    "approach road " + id + " is lowered on the portal ramp: " + approach.Outcome + " " + approach.Reason);
            }
            Check(PortalsMeetTheGround(plan, out string portals), "the portal ramps meet the ground roads at ground level: " + portals);
            Check(LoweredEndsAgree(plan, out string ends), "lowered pieces meeting at a node stand at one height there: " + ends);
            Check(LoweredStaysUnderGround(plan, out string elevations), "no lowered piece rises above the ground: " + elevations);
            Check(RoadsCleanupTests.NoSubmissionIsShorterThanItsMinimum(plan, RoadsLayerTests.FixtureCatalogue()) > 0, "no piece is shorter than its minimum");
            return 13;
        }

        /// <summary>
        /// Two tunnels cross at one point, on layers -1 and -2. The layer -2 tunnel is planned after
        /// and passes the tunnel depth under the layer -1 tunnel; neither shares a node with the other.
        /// </summary>
        private static async Task<int> ALowerLayerTunnelPassesUnderTheTunnelAboveIt()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -900, 0).Node(2, -150, 0).Node(3, 150, 0).Node(4, 900, 0)
                .Node(5, 0, -900).Node(6, 0, -150).Node(7, 0, 150).Node(8, 0, 900)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("tunnel", "yes") }, 2, 3)
                .Way(12, "primary", 3, 4)
                .Way(20, "primary", 5, 6)
                .Way(21, new[] { ("highway", "primary"), ("tunnel", "yes"), ("layer", "-2") }, 6, 7)
                .Way(22, "primary", 7, 8);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null && plan.TunnelsPlanned == 2, "both tunnels are planned: " + plan?.TunnelsPlanned + " planned, " + plan?.TunnelsSkipped + " skipped; "
                + string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Reason)));
            RoadSubmission[] upper = plan!.Submissions.Where(s => s.SourceId == "osm:way:11").ToArray(), lower = plan.Submissions.Where(s => s.SourceId == "osm:way:21").ToArray();
            Check(upper.All(s => s.Level == -1) && lower.All(s => s.Level == -2), "the levels follow the layers (a tunnel without a layer is on -1)");
            List<RoadSubmission> order = plan.Submissions.ToList();
            Check(order.FindLastIndex(s => s.Level == -1) < order.FindIndex(s => s.Level == -2) && order.FindLastIndex(s => s.Level >= 0) < order.FindIndex(s => s.Level < 0),
                "ground roads come first, then the layer -1 tunnel, then the layer -2 tunnel");
            RoadCrossing[] under = lower.SelectMany(s => s.Crossings).Where(c => c.BeneathFeature.StartsWith("road osm:way:11 ", StringComparison.Ordinal)).ToArray();
            Check(under.Length == 1 && under[0].DeckHeightMetres < under[0].BeneathHeightMetres && under[0].ClearanceMetres >= Tunnels.DepthMetres - 0.01,
                "the layer -2 tunnel passes under the layer -1 tunnel: " + string.Join(", ", under.Select(Describe)));
            var upperEnds = new HashSet<string>(upper.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }));
            Check(lower.All(s => !upperEnds.Contains(s.StartEndpoint) && !upperEnds.Contains(s.EndEndpoint)), "the two tunnels share no node");
            Check(PortalsMeetTheGround(plan, out string portals), "both tunnels' portal ramps meet the ground: " + portals);
            return 6;
        }

        /// <summary>
        /// A 600 m tunnel through a hill rising 80 m over flat ground at 100 m: the terrain comes
        /// from the Terrain Layer (a synthetic elevation tile). Along its whole length the tunnel stays
        /// under the planned ground and its portals meet the ground roads at ground level (ticket #75:
        /// without ramps down the approach roads; see GroundRoadsTests).
        /// </summary>
        private static async Task<int> ATunnelThroughAHillKeepsItsCoverAlongItsLength()
        {
            static double Hill(double x, double z) => 100d + 80d * Math.Max(0d, 1d - Math.Sqrt(x * x + z * z) / 500d);
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -950, 0).Node(2, -300, 0).Node(3, 300, 0).Node(4, 950, 0)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("tunnel", "yes"), ("name", "Hill Tunnel") }, 2, 3)
                .Way(12, "primary", 3, 4)
                .Terrain(Hill);
            ImportResult result = await osm.PlanAllAsync();
            TerrainPlan terrain = result.Plan.Terrain ?? throw new Exception("the synthetic terrain was not planned: "
                + string.Join("; ", result.Report.Layers.SelectMany(l => l.Entries).Select(e => e.Feature + ": " + e.Reason)));
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("the roads were not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Check(terrain.HeightAt(0, 0) - terrain.HeightAt(-900, 0) > 50, "the planned terrain has the hill: top " + terrain.HeightAt(0, 0).ToString("0.0", CultureInfo.InvariantCulture)
                + " m, foot " + terrain.HeightAt(-900, 0).ToString("0.0", CultureInfo.InvariantCulture) + " m");
            Check(plan.TunnelsPlanned == 1 && plan.TunnelsSkipped == 0, "the tunnel is planned: " + string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Reason)));
            RoadSubmission[] tunnel = plan.Submissions.Where(s => s.SourceId == "osm:way:11").ToArray();
            Check(KeepsCover(tunnel, terrain.HeightAt, out string cover), "the tunnel stays under the planned ground along its length: " + cover);
            Console.WriteLine("Hill tunnel: " + cover);
            Check(PortalsMeetTheGround(plan, out string portals), "the portal ramps meet the ground roads at ground level: " + portals);
            Check(LoweredEndsAgree(plan, out string ends), "lowered pieces meeting at a node stand at one height there: " + ends);
            Check(LoweredStaysUnderGround(plan, out string elevations), "no lowered piece rises above the ground: " + elevations);
            return 6;
        }

        /// <summary>
        /// A short motorway tunnel on layer -3 under a street and the layer -1 tunnel beneath that street,
        /// all over one point: it must go down 25 m, which at 5% needs a ramp of 500 m, longer than the
        /// 400 m allowed. Ticket #85: before it is left out it is planned steeper (twice its grade, then
        /// the game's 20%); at 10% its ramps fit, so it is built, reported with how steep it came out,
        /// within the game's limit, and its portals still meet the ground.
        /// </summary>
        private static async Task<int> ATunnelTooSteepAtItsGradeIsPlannedSteeper()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -900, 0).Node(2, -400, 0).Node(3, 400, 0).Node(4, 900, 0)
                .Node(11, -500, 500).Node(12, -35, 35).Node(13, 35, -35).Node(14, 500, -500)
                .Node(60, 0, -800).Node(61, 0, 800)
                .Way(50, "primary", 60, 61)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("tunnel", "yes"), ("layer", "-1") }, 2, 3)
                .Way(12, "primary", 3, 4)
                .Way(40, new[] { ("highway", "motorway"), ("oneway", "yes") }, 11, 12)
                .Way(41, new[] { ("highway", "motorway"), ("oneway", "yes"), ("tunnel", "yes"), ("layer", "-3") }, 12, 13)
                .Way(42, new[] { ("highway", "motorway"), ("oneway", "yes") }, 13, 14);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null && plan.TunnelsPlanned == 2 && plan.TunnelsSkipped == 0, "both tunnels are planned: " + plan?.TunnelsPlanned + " planned, " + plan?.TunnelsSkipped + " skipped; "
                + string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Outcome + " " + e.Reason)));
            RoadSubmission[] deep = plan!.Submissions.Where(s => s.SourceId == "osm:way:41").ToArray();
            Check(deep.Length > 0 && deep.All(s => s.Level == -3), "the layer -3 tunnel is handed over lowered");
            RoadCrossing[] under = deep.SelectMany(s => s.Crossings).Where(c => c.BeneathFeature.StartsWith("road osm:way:11 ", StringComparison.Ordinal)).ToArray();
            Check(under.Length >= 1 && under.All(c => c.ClearanceMetres >= Tunnels.DepthMetres - 0.5), "it keeps the tunnel depth under the layer -1 tunnel: " + string.Join(", ", under.Select(Describe)));
            // The approach ramps: steeper than the motorway's 5%, within the game's 20%, within 400 m of the portals.
            RoadSubmission[] ramps = plan.Submissions.Where(s => (s.SourceId == "osm:way:40" || s.SourceId == "osm:way:42") && s.Level < 0).ToArray();
            double steepest = plan.Submissions.Where(s => s.SourceId is "osm:way:40" or "osm:way:41" or "osm:way:42").Max(s => Math.Abs(s.EndHeightMetres - s.StartHeightMetres) / Length(s));
            Check(ramps.Length > 0 && steepest > Bridges.MotorwayGrade + 0.005 && steepest <= Bridges.GameSteepestGrade + 1e-6,
                "the ramps are steeper than 5% but within the game's 20%: " + (steepest * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%");
            Check(ramps.All(s => Math.Max(Math.Abs(s.Start.X), Math.Abs(s.End.X)) < 35 + 400 / Math.Sqrt(2) + 1), "the ramps stay within 400 m of the portals");
            foreach (long id in new long[] { 40, 42 })
            {
                ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:" + id + " ", StringComparison.Ordinal));
                Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains(Bridges.SteeperReason), "way " + id + " is reported planned steeper: " + entry.Outcome + " " + entry.Reason);
            }
            Check(PortalsMeetTheGround(plan, out string portals), "the portal ramps meet the ground: " + portals);
            return 8;
        }

        /// <summary>
        /// Issue #129 (the Port Authority Bus Terminal's upper-floor bus roads): a road mapped tunnel=yes on layer 3 is a
        /// covered road in a building above the ground. It is planned raised over the street it crosses, not as a tunnel,
        /// and the roads joining it are not lowered on a ramp down to it. Its report says how it was built.
        /// </summary>
        private static async Task<int> ACoveredRoadOnAPositiveLayerIsRaised()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -700, 0).Node(2, -150, 0).Node(3, 150, 0).Node(4, 700, 0)
                .Node(5, 0, -800).Node(6, 0, 800)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("tunnel", "yes"), ("layer", "3") }, 2, 3)
                .Way(12, "primary", 3, 4)
                .Way(20, "primary", 5, 6);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            string Reasons() => string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Outcome + " " + e.Reason));
            Check(plan != null && plan.TunnelsPlanned == 0 && plan.Submissions.All(s => s.Level >= 0), "nothing is planned as a tunnel: " + Reasons());
            Check(plan!.Submissions.Any(s => s.SourceId == "osm:way:11" && s.Level > 0), "the covered road is raised: "
                + string.Join(", ", plan.Submissions.Where(s => s.SourceId == "osm:way:11").Select(s => s.PieceId + " L" + s.Level)));
            ReportEntry entry = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:11 ", StringComparison.Ordinal));
            Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains(Tunnels.CoveredAboveNote, StringComparison.Ordinal), "it is reported built raised: " + entry.Outcome + " " + entry.Reason);
            Check(report.Entries.All(e => !e.Reason.Contains(Tunnels.RampReason, StringComparison.Ordinal)), "no road is lowered on a ramp down to it: " + Reasons());
            return 4;
        }

        /// <summary>
        /// Ticket #85: a bridge over a street runs straight into a tunnel under another street 300 m
        /// on, so the tunnel's west portal cannot ramp down: the road it continues is raised. The
        /// tunnel joins the bridge at the bridge's height there, descends at its grade, keeps its depth
        /// under the street, and its east portal meets the ground. The bridge is still built.
        /// </summary>
        private static async Task<int> ATunnelOffABridgeJoinsItAtItsLevel()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -900, 0).Node(2, -240, 0).Node(3, -60, 0).Node(4, 450, 0).Node(5, 900, 0)
                .Node(60, -150, -800).Node(61, -150, 800).Node(62, 300, -800).Node(63, 300, 800)
                .Way(50, "primary", 60, 61)
                .Way(51, "primary", 62, 63)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("bridge", "yes"), ("layer", "1") }, 2, 3)
                .Way(12, new[] { ("highway", "primary"), ("tunnel", "yes"), ("layer", "-1") }, 3, 4)
                .Way(13, "primary", 4, 5);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            string Reasons() => string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Outcome + " " + e.Reason));
            Check(plan != null && plan.BridgesPlanned == 1 && plan.TunnelsPlanned == 1 && plan.TunnelsSkipped == 0, "the bridge and the tunnel are planned: " + Reasons());
            RoadSubmission[] tunnel = plan!.Submissions.Where(s => s.SourceId == "osm:way:12").ToArray();
            RoadSubmission[] bridge = plan.Submissions.Where(s => s.SourceId == "osm:way:11" && s.Level > 0).ToArray();
            Check(tunnel.Length > 0 && tunnel.All(s => s.Level == -1) && bridge.Length > 0, "the tunnel is lowered and the bridge raised");
            RoadSubmission deck = bridge.Single(s => s.EndEndpoint == tunnel[0].StartEndpoint || s.StartEndpoint == tunnel[0].StartEndpoint || s.EndEndpoint == tunnel[^1].EndEndpoint || s.StartEndpoint == tunnel[^1].EndEndpoint);
            JoinDescents(plan, out string joins);
            Check(joins.StartsWith("1 lowered ends join", StringComparison.Ordinal), "the tunnel joins the bridge at the bridge's height and elevation: " + joins + "; " + string.Join(", ", plan.Submissions.Where(s => s.Level != 0).Select(s => s.PieceId + " L" + s.Level + " " + s.StartElevationMetres.ToString("0.0", CultureInfo.InvariantCulture) + "/" + s.EndElevationMetres.ToString("0.0", CultureInfo.InvariantCulture))) + "; " + Reasons());
            RoadCrossing[] under = tunnel.SelectMany(s => s.Crossings).Where(c => c.BeneathFeature.StartsWith("road osm:way:51 ", StringComparison.Ordinal)).ToArray();
            Check(under.Length >= 1 && under.All(c => c.ClearanceMetres >= Tunnels.DepthMetres - 0.01), "it keeps the tunnel depth under the street: " + string.Join(", ", under.Select(Describe)));
            Check(PortalsMeetTheGround(plan, out string portals), "the east portal meets the ground: " + portals);
            Check(LoweredEndsAgree(plan, out string ends), "lowered pieces meeting at a node stand at one height there: " + ends);
            Check(LoweredStaysUnderGround(plan, out string elevations), "only the descent from the bridge stands above the ground: " + elevations);
            Console.WriteLine("Tunnel off a bridge: " + joins + "; deck " + deck.StartElevationMetres.ToString("0.0", CultureInfo.InvariantCulture) + "/" + deck.EndElevationMetres.ToString("0.0", CultureInfo.InvariantCulture));
            return 7;
        }

        /// <summary>
        /// Ticket-121 (Monaco's Boulevard du Ténao, a tunnel under its own bridge): a short tunnel passes
        /// only under a bridge, which stands more than 8 m over the ground there (it clears two streets
        /// beside the tunnel). The bridge is not on the ground, so the tunnel does not need the tunnel
        /// depth under the ground beneath it, only the clearance under the deck and to stay under the
        /// ground: it is planned without digging its approach roads into portal ramps, and the deck
        /// stands at least the game's 7 m over it.
        /// </summary>
        private static async Task<int> ATunnelUnderABridgeOnlyStaysUnderTheGround()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -700, 0).Node(2, -40, 0).Node(3, 40, 0).Node(4, 700, 0)
                .Node(20, 0, -700).Node(21, 0, -110).Node(22, 0, 110).Node(23, 0, 700)
                .Node(30, -300, -18).Node(31, 300, -18).Node(32, -300, 18).Node(33, 300, 18)
                .Way(10, "tertiary", 1, 2)
                .Way(11, new[] { ("highway", "tertiary"), ("tunnel", "yes"), ("layer", "-1") }, 2, 3)
                .Way(12, "tertiary", 3, 4)
                .Way(40, "tertiary", 20, 21)
                .Way(41, new[] { ("highway", "tertiary"), ("bridge", "yes"), ("layer", "1") }, 21, 22)
                .Way(42, "tertiary", 22, 23)
                .Way(50, "tertiary", 30, 31)
                .Way(51, "tertiary", 32, 33);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            string Reasons() => string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Outcome + " " + e.Reason));
            Check(plan != null && plan.BridgesPlanned == 1 && plan.TunnelsPlanned == 1 && plan.TunnelsSkipped == 0, "the bridge and the tunnel are planned: " + Reasons());
            RoadSubmission[] tunnel = plan!.Submissions.Where(s => s.SourceId == "osm:way:11").ToArray();
            RoadSubmission[] deck = plan.Submissions.Where(s => s.SourceId == "osm:way:41" && s.Level > 0).ToArray();
            (RoadSubmission over, double t) = deck.SelectMany(s => Enumerable.Range(0, 65).Select(k => (s, k / 64d)))
                .OrderBy(x => Math.Abs(PointAt(x.s, x.Item2).Z)).First();
            double lowest = tunnel.Min(s => Math.Min(s.StartHeightMetres, s.EndHeightMetres));
            Check(over.HeightAt(t) >= 8 && over.HeightAt(t) - tunnel.Max(s => Math.Max(s.StartHeightMetres, s.EndHeightMetres)) >= 7,
                "the deck stands over 8 m up and at least 7 m over the tunnel: deck " + over.HeightAt(t).ToString("0.0", CultureInfo.InvariantCulture) + " m, tunnel down to " + lowest.ToString("0.0", CultureInfo.InvariantCulture) + " m");
            foreach (long id in new long[] { 10, 12 })
            {
                ReportEntry approach = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:" + id + " ", StringComparison.Ordinal));
                Check(!approach.Reason.Contains(Tunnels.RampReason) && plan.Submissions.Where(s => s.SourceId == "osm:way:" + id).All(s => s.Level == 0),
                    "approach road " + id + " is not dug into a portal ramp: " + approach.Outcome + " " + approach.Reason);
            }
            Check(KeepsCover(tunnel, (x, z) => 0d, out string cover), "the tunnel stays under the ground: " + cover);
            return 4;
        }

        /// <summary>
        /// Ticket-121 (SF's I-280 link 309010737 climbing to the San Jose Avenue deck while its tunnel
        /// 309010731 was left out; Monaco's tunnels whose "ramp would have to run along" a bridge's
        /// ramp): a bridge over a street comes down a 100 m approach road straight into a tunnel, which
        /// passes under another street 40 m past its portal, too close to get the tunnel depth even at
        /// the game's steepest grade. The approach road carries the tunnel's ramp instead of the bridge's:
        /// it runs from the bridge's height at the bridge's end down into the tunnel. Both are built, at
        /// one height where they meet, within the game's grade limit, and the tunnel keeps its depth.
        /// </summary>
        private static async Task<int> ATunnelRampsDownTheBridgeRampItContinues()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -900, 0).Node(2, -320, 0).Node(3, -120, 0).Node(4, -20, 0).Node(5, 200, 0).Node(6, 900, 0)
                .Node(60, -220, -800).Node(61, -220, 800).Node(62, 20, -800).Node(63, 20, 800)
                .Way(50, "primary", 60, 61)
                .Way(51, "primary", 62, 63)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("bridge", "yes"), ("layer", "1") }, 2, 3)
                .Way(12, "primary", 3, 4)
                .Way(13, new[] { ("highway", "primary"), ("tunnel", "yes"), ("layer", "-1") }, 4, 5)
                .Way(14, "primary", 5, 6);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            string Reasons() => string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Outcome + " " + e.Reason));
            Check(plan != null && plan.BridgesPlanned == 1 && plan.TunnelsPlanned == 1 && plan.TunnelsSkipped == 0, "the bridge and the tunnel are planned: " + Reasons());
            RoadCrossing[] under = plan!.Submissions.Where(s => s.SourceId == "osm:way:13").SelectMany(s => s.Crossings).Where(c => c.BeneathFeature.StartsWith("road osm:way:51 ", StringComparison.Ordinal)).ToArray();
            Check(under.Length >= 1 && under.All(c => c.ClearanceMetres >= Tunnels.DepthMetres - 0.5), "the tunnel keeps its depth under the street: " + string.Join(", ", under.Select(Describe)));
            var heights = new Dictionary<string, List<double>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions.Where(s => s.Level != 0))
                foreach ((string id, double h) in new[] { (s.StartEndpoint, s.StartHeightMetres), (s.EndEndpoint, s.EndHeightMetres) })
                    (heights.TryGetValue(id, out var list) ? list : heights[id] = new List<double>()).Add(h);
            string[] apart = heights.Where(p => p.Value.Max() - p.Value.Min() > 0.01).Select(p => p.Key).ToArray();
            Check(apart.Length == 0, "raised and lowered pieces meet at one height: " + string.Join(", ", apart));
            double steepest = plan.Submissions.Where(s => s.Level != 0).Max(s => Math.Abs(s.EndHeightMetres - s.StartHeightMetres) / Length(s));
            Check(steepest <= Bridges.GameSteepestGrade + 1e-6, "nothing is steeper than the game's 20%: " + (steepest * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%");
            Check(PortalsMeetTheGround(plan, out string portals), "the far portal meets the ground: " + portals);
            return 5;
        }

        /// <summary>
        /// Ticket-121 (SF's I-280 link 309010737 ending 3.1 m up at the portal of its tunnel 309010731,
        /// which was left out): a bridge's 50 m approach road runs into a tunnel that cannot be built (it
        /// ends at a dead end just past a street it must pass under). The tunnel is left out with its
        /// reason, and the approach road comes back down to the ground at the portal instead of ending
        /// in the air, within the game's steepest grade.
        /// </summary>
        private static async Task<int> ABridgeRampEndsOnTheGroundWhereItsTunnelIsLeftOut()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -900, 0).Node(2, -200, 0).Node(3, -120, 0).Node(4, -70, 0).Node(5, 60, 0)
                .Node(60, -150, -800).Node(61, -150, 800).Node(62, 30, -800).Node(63, 30, 800)
                .Way(50, "primary", 60, 61)
                .Way(51, "primary", 62, 63)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("bridge", "yes"), ("layer", "1") }, 2, 3)
                .Way(12, "primary", 3, 4)
                .Way(13, new[] { ("highway", "primary"), ("tunnel", "yes"), ("layer", "-1") }, 4, 5);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            string Reasons() => string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Outcome + " " + e.Reason));
            Check(plan != null && plan.BridgesPlanned == 1 && plan.TunnelsSkipped == 1, "the bridge is planned and the tunnel left out: " + Reasons());
            ReportEntry tunnel = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:13 ", StringComparison.Ordinal));
            Check(tunnel.Outcome == Outcome.Skipped && tunnel.Reason.StartsWith("the tunnel was not built", StringComparison.Ordinal), "the tunnel says why it was left out: " + tunnel.Outcome + " " + tunnel.Reason);
            RoadSubmission end = plan!.Submissions.Single(s => s.SourceId == "osm:way:12" && (s.EndEndpoint.Contains("osm:node:4:") || s.StartEndpoint.Contains("osm:node:4:")));
            double elevation = end.EndEndpoint.Contains("osm:node:4:") ? end.EndElevationMetres : end.StartElevationMetres;
            Check(Math.Abs(elevation) <= 0.5, "the approach road ends on the ground at the portal: " + elevation.ToString("0.0", CultureInfo.InvariantCulture) + " m (" + end.StartEndpoint + " -> " + end.EndEndpoint + "); " + Reasons());
            double steepest = plan.Submissions.Where(s => s.Level != 0).Max(s => Math.Abs(s.EndHeightMetres - s.StartHeightMetres) / Length(s));
            Check(steepest <= Bridges.GameSteepestGrade + 1e-6, "nothing is steeper than the game's 20%: " + (steepest * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%");
            return 4;
        }

        private static double Length(RoadSubmission s)
        {
            double total = 0;
            RoadPoint last = s.Start;
            for (int k = 1; k <= 16; k++) { RoadPoint p = PointAt(s, k / 16d); total += Math.Sqrt((p.X - last.X) * (p.X - last.X) + (p.Z - last.Z) * (p.Z - last.Z)); last = p; }
            return total;
        }

        /// <summary>
        /// Ticket #78 (Monaco's tunnels under the Rocher): three tunnels meet at an underground
        /// junction. The east-west pair passes under a street; the third leg leaves south and comes
        /// out 30 m past another street straight onto a bridge, so its portal cannot reach the ground.
        /// Only that leg is left out, with its reason; the east-west pair is still planned and keeps
        /// its depth under the street, and the bridge is still built.
        /// </summary>
        private static async Task<int> AJoinedTunnelNetworkLosesOnlyTheLegThatCannotReachTheSurface()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm()
                .Node(1, -900, 0).Node(2, -300, 0).Node(3, 0, 0).Node(4, 300, 0).Node(8, 900, 0)
                .Node(5, 0, -250).Node(6, 0, -500).Node(7, 0, -900)
                .Node(31, -150, -150).Node(32, -150, 300)
                .Node(41, -600, -375).Node(42, 600, -375)
                .Node(51, -600, -220).Node(52, 600, -220)
                .Way(10, "primary", 1, 2)
                .Way(11, new[] { ("highway", "primary"), ("tunnel", "yes"), ("layer", "-1") }, 2, 3)
                .Way(12, new[] { ("highway", "primary"), ("tunnel", "yes"), ("layer", "-1") }, 3, 4)
                .Way(16, "primary", 4, 8)
                .Way(13, new[] { ("highway", "primary"), ("tunnel", "yes"), ("layer", "-1") }, 3, 5)
                .Way(14, new[] { ("highway", "primary"), ("bridge", "yes"), ("layer", "1") }, 5, 6)
                .Way(15, "primary", 6, 7)
                .Way(30, "primary", 31, 32)
                .Way(40, "primary", 41, 42)
                .Way(50, "primary", 51, 52);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the Roads Layer is planned");
            string Reasons() => string.Join("; ", report.Entries.Where(e => e.Reason.Length > 0).Select(e => e.Feature + ": " + e.Outcome + " " + e.Reason));
            foreach (long id in new long[] { 11, 12 })
                Check(plan!.Submissions.Any(s => s.SourceId == "osm:way:" + id && s.Level < 0), "tunnel " + id + " is still planned: " + Reasons());
            ReportEntry leg = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:13 ", StringComparison.Ordinal));
            Check(leg.Outcome == Outcome.Skipped && leg.Reason.StartsWith("the tunnel was not built", StringComparison.Ordinal) && plan!.Submissions.All(s => s.SourceId != "osm:way:13"),
                "the leg onto the bridge is left out with its reason: " + leg.Outcome + " " + leg.Reason);
            Check(plan!.Submissions.Any(s => s.SourceId == "osm:way:14" && s.Level > 0), "the bridge is still built: " + Reasons());
            RoadCrossing[] under = plan.Submissions.Where(s => s.Level < 0).SelectMany(s => s.Crossings).Where(c => c.BeneathFeature.StartsWith("road osm:way:30 ", StringComparison.Ordinal)).ToArray();
            Check(under.Length >= 1 && under.All(c => c.ClearanceMetres >= Tunnels.DepthMetres - 0.01), "the east-west tunnel keeps its depth under the street: " + string.Join(", ", under.Select(Describe)));
            Check(PortalsMeetTheGround(plan, out string portals), "the portals left meet the ground: " + portals);
            Check(LoweredEndsAgree(plan, out string ends), "lowered pieces meeting at a node stand at one height there: " + ends);
            return 7;
        }

        /// <summary>
        /// Every source tunnel on the map of a recorded place (main roads, with terrain and water) is
        /// in the report: built, approximated, or skipped with a reason; the tunnel pieces stay the
        /// tunnel depth under the planned ground and every road above them, share no node with the
        /// roads above, meet the ground at their portals, and none is shorter than its minimum. The
        /// bridges are still planned, and planning stays within its time.
        /// </summary>
        private static async Task<int> IstanbulUnderpass()
        {
            var place = new TestPlace("istanbul", 41.0707456, 29.0509414, 14336,
                Layer.Terrain, Layer.Water, Layer.Roads, Layer.RoadNames, Layer.TrafficControl, Layer.CulDeSacs,
                Layer.Rail, Layer.Roundabouts, Layer.Paths, Layer.OutsideConnections, Layer.RoadUpgrades);
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            string? path = Environment.GetEnvironmentVariable("WORLDENGINE_CATALOGUE");
            RoadCatalogue vanilla = string.IsNullOrEmpty(path) ? RoadsLayerTests.FixtureCatalogue() : RoadCatalogue.Load(path);
            // Match the 44 available custom roads in this recording. The one-way alley
            // was unavailable, which changes the streets used for path attachments.
            var recipes = RoadBuilderRecipe.All.Concat(RoadBuilderRecipe.TramVariants)
                .Where(r => !r.Id.Contains("alley-oneway-1"));
            var catalogue = vanilla.WithRoadBuilderTypes(recipes.Select(r => new RoadType("RoadBuilderPrefab:" + r.Id,
                r.TargetWidthMeters, r.ForwardLanes, r.BackwardLanes, r.BackwardLanes == 0,
                false, true, false, 0, 0, r.BikeLanes, r.ParkingLanes, 0, new HeightRange(-1.75, 5), new HeightRange(-2, 5),
                false, RoadUpgrades.None, 0.5, 0.2, isRoadBuilder: true, sidewalks: r.Sidewalks, hasMedian: r.HasMedian,
                supportsElevated: true, supportsTunnel: true, builtInTramForward: r.TramForward, builtInTramBackward: r.TramBackward,
                tramVariantOf: r.TramOf == null ? null : "RoadBuilderPrefab:" + r.TramOf)));
            var request = new ImportRequest(place.Latitude, place.Longitude, place.RecordedLayers, place.MapSizeMetres,
                1d, smoothing: Smoothing.Light)
            {
                RoadCatalogue = catalogue,
                DetailLevel = DetailLevel.Everything, PreviewBathymetry = true, RoadRetryPause = TimeSpan.Zero
            };
            var result = await ImportPlanner.PlanAsync(request, recorded, new Progress<string>(), CancellationToken.None);
            var pieces = result.Plan.Roads!.Submissions;
            Check(pieces.Any(s => s.SourceId == "osm:way:821110110" && s.Level == -1 && s.Crossings.Any(c =>
                c.BeneathFeature.Contains("osm:way:682017862 ") && c.ClearanceMetres >= Tunnels.DepthMetres - 0.01)),
                "Gazi passes under Nuh Kuyusu at tunnel depth despite the short approach");
            Check(pieces.Any(s => s.SourceId == "osm:way:25519818" && s.Level == 0),
                "the surface street at the end of the approach stays on the ground");
            Check(result.Report.Layers.SelectMany(layer => layer.Entries).Any(e =>
                e.Feature.StartsWith("path osm:way:1413959259 ", StringComparison.Ordinal) && e.Outcome != Outcome.Skipped),
                "the repaired secondary street does not claim the independent cycleway as its sidewalk");
            Check(result.Report.Layers.SelectMany(layer => layer.Entries).Any(e =>
                e.Feature.StartsWith("road osm:way:885834293 ", StringComparison.Ordinal)
                && (e.Outcome == Outcome.Built || e.Outcome == Outcome.Approximated)),
                "Dutluk keeps its merged approach without forcing a grade above the game limit");
            return PlaceSuites.Ran(TestPlaces.SuiteName(place), 4);
        }

        private static async Task<int> EveryTunnelIsAccountedFor(TestPlace place, string name)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            OsmMainRoads? osm = recorded == null ? null : await OsmMainRoads.ReadAsync(place, recorded);
            if (recorded == null) return 0;
            if (osm == null) return PlaceSuites.Skip(TestPlaces.SuiteName(place), place, "road recording");

            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = DetailLevel.MainRoads
            };
            var timer = Stopwatch.StartNew();
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            timer.Stop();
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception(name + " roads were not planned");
            TerrainPlan? terrain = result.Plan.Terrain;
            Check(terrain != null, name + ": the terrain is planned");
            var entries = Entries(report);
            OsmWay[] tunnels = osm.Ways.Where(w => w.GradeSeparated && w.NodesOnMap > 0).ToArray();
            ReportEntry?[] outcomes = tunnels.Select(w => entries.TryGetValue(w.Id, out ReportEntry? e) ? e : null).ToArray();
            int built = outcomes.Count(e => e != null && e.Outcome == Outcome.Built), approximated = outcomes.Count(e => e != null && e.Outcome == Outcome.Approximated);
            int skipped = outcomes.Count(e => e != null && e.Outcome == Outcome.Skipped);
            string reasons = string.Join("; ", outcomes.Where(e => e != null && e.Outcome == Outcome.Skipped).GroupBy(e => Shorten(e!.Reason)).Select(g => g.Key + ": " + g.Count()));
            Console.WriteLine(name + " tunnels: " + tunnels.Length + " source tunnels: " + built + " built, " + approximated + " approximated, " + skipped + " skipped (" + reasons + "); "
                + plan.TunnelsPlanned + " runs planned, " + plan.TunnelsSkipped + " left out; " + plan.Submissions.Count(s => s.Level < 0) + " lowered pieces; bridges "
                + plan.BridgesPlanned + " planned, " + plan.BridgesSkipped + " left out; planned with terrain and water in " + timer.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            foreach (ReportEntry? e in outcomes.Where(e => e != null))
                Console.WriteLine("  " + e!.Outcome.ToString().ToLowerInvariant() + " tunnel " + e.Feature + (e.Reason.Length > 0 ? ": " + e.Reason : string.Empty));

            long[] missing = tunnels.Where(w => !entries.ContainsKey(w.Id)).Select(w => w.Id).ToArray();
            Check(missing.Length == 0, "every " + name + " tunnel is in the report; missing: " + string.Join(", ", missing.Take(10)));
            Check(outcomes.All(e => e == null || e.Outcome == Outcome.Built || e.Reason.Length > 0), "every " + name + " tunnel not simply built has its reason");
            // Review of 2026-12-01: "built" means built as a tunnel. A mapped tunnel that comes out at the ground or
            // in a cut too shallow for the game to cover says so and is approximated (Tunnels.ReportCover).
            string[] uncovered = outcomes.Where(e => e != null && e.Outcome == Outcome.Built && plan.Submissions.Any(s => s.Feature == e.Feature)
                    && !plan.Submissions.Any(s => s.Feature == e.Feature && Math.Min(-s.StartElevationMetres, -s.EndElevationMetres) >= 8d - 1e-6
                        && Math.Max(-s.StartElevationMetres, -s.EndElevationMetres) >= Tunnels.GameTunnelMetres - 1e-6))
                .Select(e => e!.Feature).ToArray();
            Check(uncovered.Length == 0, name + ": every tunnel reported built has a piece the game covers as a tunnel; not: " + string.Join(", ", uncovered.Take(5)));
            Check(outcomes.All(e => e == null || !(e.Reason.Contains(Tunnels.OpenCutNote) || e.Reason.Contains(Tunnels.GroundNote)) || e.Outcome != Outcome.Built),
                name + ": a tunnel built as an open cut or at the ground is not reported built");
            TransportWay[] sourceTunnels = plan.SourceDataset!.Ways.Where(w => Tunnels.IsMapped(w)
                && RoadSelection.Classify(w.Semantics) is not (RoadSelection.WayKind.Path or RoadSelection.WayKind.NotARoad or RoadSelection.WayKind.NotInUse)).ToArray();
            string[] unaccounted = sourceTunnels.Where(w => !entries.TryGetValue(w.OsmWayId, out ReportEntry? e)
                || (e.Outcome == Outcome.Skipped && !e.Reason.Contains("mapped ends are at"))).Select(RoadsLayer.SourceId).ToArray();
            Check(unaccounted.Length == 0, name + ": all " + sourceTunnels.Length + " road tunnel ways have an outcome, even outside the map or current Detail level; missing: "
                + string.Join(", ", unaccounted.Take(10)));
            Check(report.Entries.All(e => !e.Reason.Contains("milestone 4")), name + ": no road is deferred to milestone 4 any more");
            HashSet<RoadSubmission> descents = JoinDescents(plan, out string joins);
            Console.WriteLine(name + ": " + joins);
            Check(KeepsCover(plan.Submissions.Where(s => s.Level < 0 && !descents.Contains(s) && tunnels.Any(w => "osm:way:" + w.Id.ToString(CultureInfo.InvariantCulture) == s.SourceId)).ToArray(), terrain!.HeightAt, out string cover),
                name + ": every tunnel piece stays under the planned ground: " + cover);
            Check(PortalsMeetTheGround(plan, out string portals), name + ": every tunnel's portal ramps meet the ground roads at ground level: " + portals);
            Check(LoweredEndsAgree(plan, out string ends), name + ": lowered pieces meeting at a node stand at one height there: " + ends);
            Check(LoweredStaysUnderGround(plan, out string elevations), name + ": no lowered piece rises above the ground: " + elevations);
            Check(TunnelsShareNoNodeAbove(plan, out string shared), name + ": no tunnel piece shares a node with a road it passes under: " + shared);
            Check(RoadsCleanupTests.NoSubmissionIsShorterThanItsMinimum(plan, catalogue) > 0, name + ": no raised or lowered piece is shorter than its minimum");
            RoadCrossing[] above = plan.Submissions.Where(s => s.Level < 0).SelectMany(s => s.Crossings).Where(c => c.Beneath != RoadCrossing.Water).ToArray();
            var low = above.Where(c => c.ClearanceMetres < Tunnels.DepthMetres - 0.01).ToArray();
            Check(low.Length == 0, name + ": every tunnel keeps the tunnel depth under the roads it passes beneath: " + string.Join(", ", low.Take(5).Select(Describe)));
            Check(timer.Elapsed.TotalSeconds < 30, name + ": planning terrain, water and main roads with bridges and tunnels takes under 30 s (" + timer.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");
            Console.WriteLine(name + " lowered pieces: " + cover + "; " + portals + "; " + above.Length + " roads passed under");
            int checks = 16;
            if (place == TestPlaces.SanFrancisco) checks += StocktonTunnelReachesBothPortals(plan, terrain!);
            return PlaceSuites.Ran(TestPlaces.SuiteName(place), checks);
        }

        private static int StocktonTunnelReachesBothPortals(RoadsPlan plan, TerrainPlan terrain)
        {
            const string stockton = "osm:way:417099350";
            RoadSubmission[] tube = plan.Submissions.Where(s => s.SourceId == stockton && s.Level < 0).ToArray();
            double[] cover = tube.SelectMany(s => Enumerable.Range(0, 17).Select(i =>
            {
                double along = i / 16d;
                RoadPoint p = PointAt(s, along);
                return terrain.HeightAt(p.X, p.Z) - s.HeightAt(along);
            })).ToArray();
            Check(cover.Length > 0 && cover.Min() >= -0.25 && cover.Max() >= Tunnels.DepthMetres,
                "Stockton Tunnel (way 417099350) follows its mapped run below ground and reaches tunnel depth");
            var ends = tube.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).GroupBy(id => id)
                .Where(g => g.Count() == 1).Select(g => g.Key).ToArray();
            Check(ends.Length == 2 && ends.All(id => plan.Submissions.Any(s => s.SourceId != stockton
                    && s.Name == "Stockton Street" && (s.StartEndpoint == id || s.EndEndpoint == id))),
                "both Stockton Tunnel portals share an endpoint with Stockton Street");
            return 2;
        }

        // Each tunnel piece's road surface, at points along it, is under the ground (ticket #75: within
        // Tunnels.AboveGroundMetres, where the game still builds a ground road; the tunnel depth is
        // required only under the roads and water above it, checked by their crossings).
        private static bool KeepsCover(IReadOnlyList<RoadSubmission> pieces, Func<double, double, double> ground, out string what)
        {
            double least = double.PositiveInfinity;
            string at = string.Empty;
            int samples = 0;
            foreach (RoadSubmission s in pieces)
                for (int k = 0; k <= 16; k++)
                {
                    RoadPoint p = PointAt(s, k / 16d);
                    double cover = ground(p.X, p.Z) - s.HeightAt(k / 16d);
                    samples++;
                    if (cover < least) { least = cover; at = s.PieceId + " at " + p; }
                }
            what = pieces.Count + " tunnel pieces, " + samples + " points; least cover " + (samples == 0 ? "none" : least.ToString("0.00", CultureInfo.InvariantCulture) + " m " + at);
            // The planner samples the ground every 2 m and at the road's edges; between samples the
            // bilinear terrain can stand a little lower.
            return samples == 0 || least >= -Tunnels.AboveGroundMetres - 0.25;
        }

        // Where a lowered piece meets a ground-level piece, it is at ground level.
        private static bool PortalsMeetTheGround(RoadsPlan plan, out string what)
        {
            var ground = new HashSet<string>(plan.Submissions.Where(s => s.Level == 0).SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }), StringComparer.Ordinal);
            var bad = new List<string>();
            int ends = 0;
            foreach (RoadSubmission s in plan.Submissions.Where(s => s.Level < 0))
            {
                if (ground.Contains(s.StartEndpoint)) { ends++; if (Math.Abs(s.StartElevationMetres) > 0.01) bad.Add(s.PieceId + " start " + s.StartElevationMetres.ToString("0.0", CultureInfo.InvariantCulture)); }
                if (ground.Contains(s.EndEndpoint)) { ends++; if (Math.Abs(s.EndElevationMetres) > 0.01) bad.Add(s.PieceId + " end " + s.EndElevationMetres.ToString("0.0", CultureInfo.InvariantCulture)); }
            }
            what = ends + " portal ends checked" + (bad.Count > 0 ? "; lowered: " + string.Join(", ", bad.Take(5)) : string.Empty);
            return bad.Count == 0;
        }

        private static bool LoweredEndsAgree(RoadsPlan plan, out string what)
        {
            var heights = new Dictionary<string, List<double>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions.Where(s => s.Level < 0))
            {
                Add(s.StartEndpoint, s.StartHeightMetres);
                Add(s.EndEndpoint, s.EndHeightMetres);
            }
            void Add(string id, double h) { if (!heights.TryGetValue(id, out var list)) heights.Add(id, list = new List<double>()); list.Add(h); }
            string[] bad = heights.Where(p => p.Value.Max() - p.Value.Min() > 0.01).Select(p => p.Key + " " + string.Join("/", p.Value.Select(h => h.ToString("0.0", CultureInfo.InvariantCulture)))).ToArray();
            what = heights.Count + " lowered nodes" + (bad.Length > 0 ? "; differing: " + string.Join(", ", bad.Take(5)) : string.Empty);
            return bad.Length == 0;
        }

        // Ticket #85: a tunnel that cannot get a ramp to the ground because the road it continues is
        // raised joins that road at the road's level, and descends from there at its grade. The lowered
        // pieces standing above the ground are those reached from such a join through lowered pieces
        // above the ground; each join has the raised and the lowered piece at one height.
        private static HashSet<RoadSubmission> JoinDescents(RoadsPlan plan, out string what)
        {
            var raised = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions.Where(s => s.Level > 0))
            {
                if (s.StartElevationMetres > 0.5) raised[s.StartEndpoint] = s.StartHeightMetres;
                if (s.EndElevationMetres > 0.5) raised[s.EndEndpoint] = s.EndHeightMetres;
            }
            RoadSubmission[] above = plan.Submissions.Where(s => s.Level < 0 && (s.StartElevationMetres > 0.01 || s.EndElevationMetres > 0.01)).ToArray();
            var reached = new HashSet<RoadSubmission>();
            var nodes = new Queue<string>();
            int joins = 0, apart = 0;
            foreach (RoadSubmission s in plan.Submissions.Where(s => s.Level < 0))
                foreach ((string id, double h) in new[] { (s.StartEndpoint, s.StartHeightMetres), (s.EndEndpoint, s.EndHeightMetres) })
                    if (raised.TryGetValue(id, out double r)) { joins++; if (Math.Abs(r - h) > 0.01) apart++; nodes.Enqueue(id); }
            while (nodes.Count > 0)
            {
                string id = nodes.Dequeue();
                foreach (RoadSubmission s in above.Where(s => s.StartEndpoint == id || s.EndEndpoint == id))
                    if (reached.Add(s)) { nodes.Enqueue(s.StartEndpoint); nodes.Enqueue(s.EndEndpoint); }
            }
            what = joins + " lowered ends join a raised road at its level, " + reached.Count + " lowered pieces descend from them above the ground" + (apart > 0 ? "; " + apart + " joins at another height" : string.Empty);
            if (apart > 0) throw new Exception("Tunnels check failed: a lowered piece joins a raised road at another height: " + what);
            return reached;
        }

        private static bool LoweredStaysUnderGround(RoadsPlan plan, out string what)
        {
            HashSet<RoadSubmission> descents = JoinDescents(plan, out _);
            RoadSubmission[] lowered = plan.Submissions.Where(s => s.Level < 0).ToArray();
            string[] bad = lowered.Where(s => !descents.Contains(s) && (s.StartElevationMetres > 0.01 || s.EndElevationMetres > 0.01))
                .Select(s => s.PieceId + " " + s.StartElevationMetres.ToString("0.0", CultureInfo.InvariantCulture) + "/" + s.EndElevationMetres.ToString("0.0", CultureInfo.InvariantCulture)).ToArray();
            what = lowered.Length + " lowered pieces" + (bad.Length > 0 ? "; above the ground: " + string.Join(", ", bad.Take(5)) : string.Empty);
            return bad.Length == 0;
        }

        // A tunnel piece passing under a road shares no endpoint with the part of that road above it.
        private static bool TunnelsShareNoNodeAbove(RoadsPlan plan, out string what)
        {
            var byPiece = plan.Submissions.GroupBy(s => s.PieceId).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            int crossings = 0, shared = 0;
            foreach (RoadSubmission s in plan.Submissions.Where(x => x.Level < 0))
                foreach (RoadCrossing c in s.Crossings.Where(c => c.Beneath != RoadCrossing.Water))
                {
                    crossings++;
                    if (!byPiece.TryGetValue(c.Beneath, out RoadSubmission[]? above)) continue;
                    foreach (RoadSubmission b in above.Where(b => Near(b, c.X, c.Z, 2)))
                        if (b.StartEndpoint == s.StartEndpoint || b.StartEndpoint == s.EndEndpoint || b.EndEndpoint == s.StartEndpoint || b.EndEndpoint == s.EndEndpoint) shared++;
                }
            what = crossings + " crossings, " + shared + " sharing a node";
            return shared == 0;
        }

        private static Dictionary<long, ReportEntry> Entries(LayerReport report)
        {
            var result = new Dictionary<long, ReportEntry>();
            foreach (ReportEntry e in report.Entries)
            {
                if (!e.Feature.StartsWith("road osm:way:", StringComparison.Ordinal)) continue;
                string id = e.Feature.Substring("road osm:way:".Length).Split(' ')[0];
                if (long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && !result.ContainsKey(n)) result.Add(n, e);
            }
            return result;
        }

        private static string Shorten(string reason)
        {
            if (!reason.StartsWith(Tunnels.TooSteepReason, StringComparison.Ordinal)) return reason.Length > 60 ? reason.Substring(0, 60) + "..." : reason;
            return "too steep, " + (reason.Contains("longer than") ? "ramp too long" : reason.Contains("raised on a bridge") ? "approach is a bridge" : reason.Contains("loop") ? "loop" : "other");
        }

        private static string Describe(RoadCrossing c) =>
            c.Beneath + " at (" + c.X.ToString("0", CultureInfo.InvariantCulture) + ", " + c.Z.ToString("0", CultureInfo.InvariantCulture) + "): road " + c.DeckHeightMetres.ToString("0.0", CultureInfo.InvariantCulture)
            + " m, above it " + c.BeneathHeightMetres.ToString("0.0", CultureInfo.InvariantCulture) + " m";

        private static bool Near(RoadSubmission s, double x, double z, double within)
        {
            for (int k = 0; k <= 32; k++)
            {
                RoadPoint p = PointAt(s, k / 32d);
                if ((p.X - x) * (p.X - x) + (p.Z - z) * (p.Z - z) <= within * within) return true;
            }
            return false;
        }

        private static RoadPoint PointAt(RoadSubmission s, double t)
        {
            double u = 1 - t;
            return new RoadPoint(
                u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X,
                u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z);
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Tunnels check failed: " + what);
        }
    }
}
