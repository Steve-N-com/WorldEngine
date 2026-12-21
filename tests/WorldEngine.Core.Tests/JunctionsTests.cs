using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Complex junctions and road widths (ticket #65), through the plan seam: ordinary streets get
    /// an ordinary two-lane road, junctions whose road surfaces overlap become one junction, short
    /// turn channels at a junction corner are left to the junction, and Mace Boulevard at Chiles
    /// Road (Davis) plans as one junction with its four arms.
    /// </summary>
    internal static class JunctionsTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await ATurnChannelAtAJunctionCornerIsLeftToTheJunction();
            checks += await AChannelWithoutADirectedBypassIsKept();
            checks += await JunctionsWithinTheRoadsFootprintBecomeOne();
            checks += await DavisStreets();
            Console.WriteLine("Junction tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> ATurnChannelAtAJunctionCornerIsLeftToTheJunction()
        {
            // A crossroads of two secondary roads at the origin; a one-way slip road (secondary_link)
            // cuts the south-west corner from the west arm to the south arm, and a motorway ramp
            // does the same at the north-east corner.
            var osm = new RoadsCleanupTests.SyntheticOsm();
            osm.Node(1, -300, 0).Node(2, -60, 0).Node(3, 0, 0).Node(4, 300, 0).Node(5, 60, 0)
               .Node(6, 0, -300).Node(7, 0, -60).Node(8, 0, 300).Node(9, 0, 60)
               .Node(10, -40, -15).Node(11, -15, -40)
               .Node(12, 40, 15).Node(13, 15, 40);
            osm.Way(100, "secondary", 1, 2, 3, 5, 4)
               .Way(200, "secondary", 6, 7, 3, 9, 8)
               .Way(300, new[] { ("highway", "secondary_link"), ("oneway", "yes") }, 2, 10, 11, 7)
               .Way(400, new[] { ("highway", "motorway_link"), ("oneway", "yes") }, 5, 12, 13, 9);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the roads are planned");
            Check(plan!.Submissions.All(s => s.SourceId != "osm:way:300"), "the slip road at the corner is not handed to the game");
            ReportEntry slip = report.Entries.Single(e => e.Feature.StartsWith("road osm:way:300 ", StringComparison.Ordinal));
            Check(slip.Outcome == Outcome.Approximated && slip.Reason.Contains("turn channel"), "the slip road is approximated as part of the junction: " + slip.Outcome + " " + slip.Reason);
            Check(plan.Submissions.Any(s => s.SourceId == "osm:way:400"), "a motorway ramp is kept");
            return 4;
        }

        private static async Task<int> AChannelWithoutADirectedBypassIsKept()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm();
            osm.Node(1, -300, 0).Node(2, -60, 0).Node(3, 0, 0).Node(4, 300, 0)
                .Node(5, 0, -300).Node(6, 0, -60).Node(7, 0, 300).Node(8, -40, -15).Node(9, -15, -40);
            osm.Way(10, new[] { ("highway", "secondary"), ("oneway", "yes") }, 4, 3, 2, 1)
                .Way(20, "secondary", 5, 6, 3, 7)
                .Way(30, new[] { ("highway", "secondary_link"), ("oneway", "yes") }, 2, 8, 9, 6);
            (RoadsPlan? plan, _) = await osm.PlanAsync();
            Check(plan!.Submissions.Any(s => s.SourceId == "osm:way:30"), "a turn channel that cannot be reached in its direction through the junction is kept");
            return 1;
        }

        private static async Task<int> JunctionsWithinTheRoadsFootprintBecomeOne()
        {
            // A primary road (Medium Road, 24 m wide) with two tertiary streets meeting it from
            // either side 18 m apart: longer than the game's minimum piece, but the two junctions
            // lie within each other's road surface, so they are one junction.
            var osm = new RoadsCleanupTests.SyntheticOsm();
            osm.Node(1, -300, 0).Node(2, 0, 0).Node(3, 18, 0).Node(4, 300, 0)
               .Node(5, 0, -200).Node(6, 18, 200);
            osm.Way(10, "primary", 1, 2, 3, 4)
               .Way(20, "tertiary", 5, 2)
               .Way(30, "tertiary", 6, 3);
            (RoadsPlan? plan, LayerReport report) = await osm.PlanAsync();
            Check(plan != null, "the roads are planned");
            var ends = plan!.Submissions.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).GroupBy(x => x).Where(g => g.Count() >= 3).ToArray();
            Check(ends.Length == 1, "one junction where the two streets meet the primary road, not " + ends.Length);
            Check(ends[0].Count() == 4, "the junction has four arms, not " + ends[0].Count());
            Check(report.Entries.Any(e => e.Outcome == Outcome.Approximated && e.Reason.Contains("merged into one junction")), "the merge is reported");
            return 4;
        }

        private static async Task<int> DavisStreets()
        {
            ISourceData? recorded = TestPlaces.OpenRecording(TestPlaces.Davis);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude, new[] { Layer.Roads }, TestPlaces.Davis.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = DetailLevel.Streets
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan? plan = result.Plan.Roads;
            if (plan == null) return PlaceSuites.Skip(TestPlaces.SuiteName(TestPlaces.Davis), TestPlaces.Davis, "road recording");
            var types = catalogue.Types.ToDictionary(t => t.PrefabId);
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            int checks = 0;

            // Downtown streets are ordinary two-lane streets: one lane each way (or a one-way street).
            // One stretch of L Street has a dedicated backward turn lane. (5th Street is not
            // here: parts of it are tagged with two travel lanes each way.)
            foreach (string street in new[] { "3rd Street", "4th Street", "F Street", "G Street", "L Street" })
            {
                RoadSubmission[] pieces = plan.Submissions.Where(s => s.Name == street).ToArray();
                Check(pieces.Length > 0, street + " is planned");
                foreach (RoadSubmission s in pieces)
                {
                    RoadType t = types[s.PrefabId];
                    // The recording tags one forward lane and two backward (left|none).
                    // The asymmetric prefab is oriented with the two lanes going backward.
                    if (s.SourceId == "osm:way:1347176799")
                    {
                        Check(s.PrefabId == "RoadPrefab:Small Road Asymmetric",
                            "L Street keeps its mapped 1+2 lanes on " + s.PieceId + ", got " + s.PrefabId);
                        continue;
                    }
                    // Where the street really is a divided road its merged carriageways keep their lanes.
                    bool divided = s.PrefabId.Contains("Divided");
                    Check(divided || (t.OneWay ? t.ForwardLanes <= 2 : t.ForwardLanes == 1 && t.BackwardLanes == 1), street + " piece " + s.PieceId + " is a two-lane road, not " + s.PrefabId);
                }
                checks += 1 + pieces.Length;
            }

            // Mace Boulevard at Chiles Road: one junction, four arms (Mace north and south, Chiles
            // west and east), no slip roads, no second junction tangled into it.
            string[] junctions = plan.Submissions
                .SelectMany(s => new[] { (Id: s.StartEndpoint, s.Name), (Id: s.EndEndpoint, s.Name) })
                .GroupBy(e => e.Id)
                .Where(g => g.Any(e => e.Name == "Mace Boulevard") && g.Any(e => e.Name == "Chiles Road"))
                .Select(g => g.Key).ToArray();
            Check(junctions.Length == 1, "Mace Boulevard meets Chiles Road at one junction, not " + junctions.Length + ": " + string.Join(", ", junctions));
            string mace = junctions[0];
            RoadSubmission[] arms = plan.Submissions.Where(s => s.StartEndpoint == mace || s.EndEndpoint == mace).ToArray();
            RoadPoint centre = arms[0].StartEndpoint == mace ? arms[0].Start : arms[0].End;
            Check(arms.Length == 4, "the junction has four arms, not " + arms.Length + ": " + string.Join("; ", arms.Select(a => a.Name + " " + a.PrefabId)));
            Check(arms.Count(a => a.Name == "Mace Boulevard") == 2 && arms.Count(a => a.Name == "Chiles Road") == 2, "two arms are Mace Boulevard and two Chiles Road");
            Check(arms.Where(a => a.Name == "Mace Boulevard").All(a => !types[a.PrefabId].OneWay), "Mace Boulevard meets Chiles Road as one two-way divided road, not two carriageways");
            foreach (long slip in new[] { 565356662L, 565356665L, 565356667L })
            {
                string id = "osm:way:" + slip.ToString(CultureInfo.InvariantCulture);
                Check(plan.Submissions.All(s => s.SourceId != id), "slip road " + id + " at the junction corner is left to the junction");
                Check(report.Entries.Any(e => e.Feature.StartsWith("road " + id + " ", StringComparison.Ordinal) && e.Outcome == Outcome.Approximated), "slip road " + id + " is reported approximated");
            }
            int nearby = JunctionNodes(plan).Count(n => n.Id != mace && Distance(n.Position, centre) < 30);
            Check(nearby == 0, "no other junction within 30 m of Mace Boulevard at Chiles Road (" + nearby + ")");
            checks += 6 + 6;

            int acute = AcuteEnds(plan, types);
            Console.WriteLine("Davis Streets: " + plan.Submissions.Count + " submissions, " + plan.JunctionsMerged + " junctions merged, "
                + plan.DividedRoadsMerged + " divided stretches merged, " + acute + " road ends overlapping a neighbour at a sharp angle");
            return PlaceSuites.Ran(TestPlaces.SuiteName(TestPlaces.Davis), checks);
        }

        private static IEnumerable<(string Id, RoadPoint Position)> JunctionNodes(RoadsPlan plan) =>
            plan.Submissions.SelectMany(s => new[] { (Id: s.StartEndpoint, P: s.Start), (Id: s.EndEndpoint, P: s.End) })
                .GroupBy(e => e.Id).Where(g => g.Count() >= 3).Select(g => (g.Key, g.First().P));

        /// <summary>
        /// Road ends at a junction whose surface overlaps a neighbouring road's for more than half
        /// the shorter piece: the game's node geometry then eats the piece (an invalid shape).
        /// </summary>
        internal static int AcuteEnds(RoadsPlan plan, IReadOnlyDictionary<string, RoadType> types)
        {
            int count = 0;
            var ends = plan.Submissions.SelectMany(s => new[] { (Id: s.StartEndpoint, S: s, Start: true), (Id: s.EndEndpoint, S: s, Start: false) }).GroupBy(e => e.Id);
            foreach (var node in ends)
            {
                var list = node.ToArray();
                for (int i = 0; i < list.Length; i++)
                    for (int j = i + 1; j < list.Length; j++)
                    {
                        RoadPoint u = Leaving(list[i].S, list[i].Start), v = Leaving(list[j].S, list[j].Start);
                        double cos = Math.Max(-1, Math.Min(1, u.X * v.X + u.Z * v.Z)), angle = Math.Acos(cos);
                        double reach = (types[list[i].S.PrefabId].WidthMeters + types[list[j].S.PrefabId].WidthMeters) / 2 / Math.Max(Math.Sin(angle), 1e-3);
                        if (angle < Math.PI / 2 && reach > Math.Min(Length(list[i].S), Length(list[j].S)) / 2) count++;
                    }
            }
            return count;
        }

        private static RoadPoint Leaving(RoadSubmission s, bool atStart)
        {
            RoadPoint o = atStart ? s.Start : s.End;
            foreach (RoadPoint p in atStart ? new[] { s.Control1, s.Control2, s.End } : new[] { s.Control2, s.Control1, s.Start })
            {
                double d = Distance(o, p);
                if (d > 1e-6) return new RoadPoint((p.X - o.X) / d, (p.Z - o.Z) / d);
            }
            return new RoadPoint(1, 0);
        }

        private static double Length(RoadSubmission s)
        {
            double l = 0;
            RoadPoint p = s.Start;
            for (int i = 1; i <= 16; i++)
            {
                double t = i / 16d, u = 1 - t;
                var q = new RoadPoint(u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X,
                    u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z);
                l += Distance(p, q); p = q;
            }
            return l;
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
