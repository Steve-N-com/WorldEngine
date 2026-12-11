using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    internal static class HonoluluJunctionTests
    {
        internal static async Task<int> Run()
        {
            TestPlace place = TestPlaces.HonoluluCity;
            string suite = TestPlaces.SuiteName(place);
            string recording = TestPlaces.RecordingFolder(place);
            if (!Directory.Exists(Path.Combine(recording, "requests")))
                recording = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "..", "LocalLow", "Colossal Order", "Cities Skylines II", "WorldEngine", "cache");
            if (!Directory.Exists(Path.Combine(recording, "requests"))) return PlaceSuites.Skip(suite, place, "recording or replay cache");
            string? exportedCatalogue = Environment.GetEnvironmentVariable("WORLDENGINE_CATALOGUE");
            RoadCatalogue catalogue = string.IsNullOrEmpty(exportedCatalogue) ? RoadsLayerTests.FixtureCatalogue() : RoadCatalogue.Load(exportedCatalogue);
            var request = new ImportRequest(place.Latitude, place.Longitude,
                new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Roundabouts, Layer.OutsideConnections, Layer.RoadNames, Layer.TrafficControl },
                place.MapSizeMetres, surroundingsSizeMetres: TestPlaces.SurroundingsSizeMetres(place), smoothing: Smoothing.Light)
            { RoadCatalogue = catalogue, DetailLevel = DetailLevel.Everything, RoadRetryPause = TimeSpan.Zero };
            ImportResult result = await ImportPlanner.PlanAsync(request, new RecordedSourceData(recording, allowSameArea: true), null, CancellationToken.None);
            if (result.Plan.Roads?.Source != RoadSource.OpenStreetMap) return PlaceSuites.Skip(suite, place, "recorded OSM roads for Honolulu City");
            int checks = CheckH201(result) + CheckPlan(result, catalogue);

            request.DetailLevel = DetailLevel.Streets;
            request.RoadCatalogue = string.IsNullOrEmpty(exportedCatalogue) ? catalogue.WithRoadBuilderTypes(RoadBuilderRecipe.All.Select(r =>
                new RoadType("RoadBuilderPrefab:" + r.Id, r.TargetWidthMeters, r.ForwardLanes, r.BackwardLanes, r.BackwardLanes == 0,
                    false, true, false, 0, 0, r.BikeLanes, r.ParkingLanes, 0, new HeightRange(-0.4, 5), new HeightRange(-2, 5),
                    false, RoadUpgrades.None, 0.5, 0.2, isRoadBuilder: true, sidewalks: r.Sidewalks, hasMedian: r.HasMedian,
                    supportsElevated: true, supportsTunnel: true))) : catalogue;
            ImportResult streets = await ImportPlanner.PlanAsync(request, new RecordedSourceData(recording, allowSameArea: true), null, CancellationToken.None);
            if (streets.Plan.Roads?.Source != RoadSource.OpenStreetMap) return PlaceSuites.Skip(suite, place, "recorded Streets OSM roads for Honolulu City");
            return PlaceSuites.Ran(suite, checks + CheckH201(streets) + CheckStreets(streets, request.RoadCatalogue));
        }

        private static int CheckH201(ImportResult result)
        {
            const string freeway = "osm:way:210524936";
            const string join = "divided:osm:way:1576012471:part:000000:joint:2";
            var exceptions = result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries.Where(e => e.Reason.Contains("documented H201 merge exception")).ToArray();
            if (exceptions.Length != 1 || !exceptions[0].Feature.Contains(freeway + " ")
                || !exceptions[0].Reason.Contains("10.807 m sideways") || !exceptions[0].Reason.Contains("5.476 m along")
                || !exceptions[0].Reason.Contains("splits two junctions and overlaps the decks"))
                throw new InvalidOperationException("H201 must retain its measured exception on the mapped Moanalua Freeway end");
            if (!result.Plan.Roads!.Submissions.Any(s => s.SourceId == freeway && SubmissionBatches.Endpoints(s).Contains(join)))
                throw new InvalidOperationException("H201 must retain the same freeway join");
            return 2;
        }

        private static int CheckStreets(ImportResult result, RoadCatalogue catalogue)
        {
            RoadsPlan roads = result.Plan.Roads!;
            TerrainPlan terrain = result.Plan.Terrain!;
            var ways = roads.SourceDataset!.Ways.ToDictionary(RoadsLayer.SourceId);
            var types = catalogue.Types.GroupBy(t => t.PrefabId).ToDictionary(g => g.Key, g => g.First());
            var pieces = roads.Submissions;
            var byNode = pieces.SelectMany(s => SubmissionBatches.Endpoints(s).Select(n => (n, s))).ToLookup(a => a.n, a => a.s);
            Func<RoadSubmission, double> width = ShapeModel.Widths(catalogue);
            bool Mainline(RoadSubmission s) => ways.TryGetValue(s.SourceId, out var way) && way.Semantics.Highway == "motorway";
            bool Street(RoadSubmission s) => s.Level == 0 && ways.TryGetValue(s.SourceId, out var way)
                && way.Semantics.Highway != "motorway" && way.Semantics.Highway != "motorway_link";
            bool SharedSourceNode(RoadSubmission a, RoadSubmission b) => ways[a.SourceId].OrderedNodeIds.Intersect(ways[b.SourceId].OrderedNodeIds).Any();
            var motorway = pieces.Where(Mainline).ToArray();
            var shared = motorway.SelectMany(s => SubmissionBatches.Endpoints(s).SelectMany(n => byNode[n]
                .Where(t => Street(t) && !SharedSourceNode(s, t)).Select(t => (s, t)))).Distinct().ToArray();
            var overlaps = Clearance.Overlaps(pieces, width, terrain.HeightAt, anchor: i => pieces[i].Level >= 0 && Mainline(pieces[i]),
                pairFilter: (a, b) => Street(pieces[b]) && !SharedSourceNode(pieces[a], pieces[b]));
            bool Dangerous(Clearance.Overlap o)
            {
                var m = Clearance.Measure(o, (i, t, ground) => pieces[i].Level == 0 ? ground : pieces[i].HeightAt(t), pieces, types,
                    i => Clearance.Elevated(pieces[i], terrain.HeightAt), actualUpperRange: true);
                return m.Gap < m.Need;
            }
            var clashes = overlaps.Where(Dangerous).ToArray();
            Console.WriteLine($"  Streets motorway/ground street conflicts without a source node {shared.Length} shared nodes, {clashes.Length} overlaps without clearance");
            Check(shared.Length == 0 && clashes.Length == 0, "Ground streets have no unmapped motorway junction or outline overlap without clearance: "
                + string.Join(", ", shared.Select(pair => pair.s.PieceId + " / " + pair.t.PieceId)
                    .Concat(clashes.Select(o => pieces[o.A].PieceId + " / " + pieces[o.B].PieceId))));
            Check(pieces.Any(s => s.Name == "Harding Avenue" && s.Level == 0) && motorway.Any(s => s.Level > 0),
                "Harding Avenue and raised motorway decks both remain in the plan");

            RoadSubmission[] Way(long id) => pieces.Where(s => s.SourceId == "osm:way:" + id).ToArray();
            RoadSubmission[] kalakaua = Way(470433972).Concat(Way(1164869886)).ToArray();
            RoadSubmission[] kuhio = Way(12220223).Concat(Way(435973807)).ToArray();
            double forkOverlap = (from k in kalakaua from u in kuhio let relation = SharedEnd(k, u)
                select relation != null && GroundRoadRecovery.Angle(k, u, relation) < 30
                    ? DivergeStems.OutlineOverlapMetres(k, u, width(k), width(u))
                    : StreetScores.ParallelOverlapMetres(k, u, width(k), width(u))).Sum();
            Console.WriteLine(FormattableString.Invariant($"  Kalākaua/Kūhiō extended fork overlap {forkOverlap:0.0} m"));
            Check(kalakaua.Length > 0 && kuhio.Length > 0 && kuhio.Any(u => kalakaua.Any(k => SharedEnd(k, u) != null))
                && forkOverlap < 8, "Kalākaua and Kūhiō share a junction with less than 8 m of extended outline overlap");

            var exit = Way(37450487).Single();
            Check(SubmissionBatches.Endpoints(exit).All(n => byNode[n].Any(s => s != exit && Mainline(s))),
                "The Exit 24A through carriageway connects at both ends");
            var opposite = Way(37450485).Concat(Way(67403873)).Concat(Way(1109026799)).ToArray();
            double exitOverlap = opposite.Sum(o => StreetScores.ParallelOverlapMetres(exit, o, width(exit), width(o)));
            Console.WriteLine(FormattableString.Invariant($"  Exit 24A opposing through deck overlap {exitOverlap:0.0} m"));
            Check(opposite.Length > 0 && exitOverlap < 8, "The short Exit 24A carriageway clears the opposing through deck");
            var merged = Way(67136370).Where(s => s.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, StringComparison.Ordinal)).ToArray();
            double grade = merged.Select(s => Math.Abs(s.EndHeightMetres - s.StartHeightMetres) / RoadsFinish.LengthOf(s)).DefaultIfEmpty().Max();
            Console.WriteLine(FormattableString.Invariant($"  Exit 24A merged deck steepest grade {grade:P1}"));
            Check(merged.Length > 0 && grade <= Bridges.GameSteepestGrade + 1e-4
                && merged.All(s => SubmissionBatches.Endpoints(s).All(n => byNode[n].Count() > 1)),
                "The adjacent merged carriageway connects at both ends and stays within the game's grade limit");
            return 6;

            static string? SharedEnd(RoadSubmission a, RoadSubmission b) =>
                SubmissionBatches.Endpoints(a).Intersect(SubmissionBatches.Endpoints(b)).FirstOrDefault();
            static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
        }

        private static int CheckPlan(ImportResult result, RoadCatalogue catalogue)
        {
            RoadsPlan roads = result.Plan.Roads!;
            TerrainPlan terrain = result.Plan.Terrain!;
            var byWay = roads.Submissions.ToLookup(s => s.SourceId);
            RoadSubmission[] Way(long id) => byWay["osm:way:" + id].ToArray();
            var joins = roads.Submissions.SelectMany(s => SubmissionBatches.Endpoints(s).Select(id => (id, s)))
                .ToLookup(arm => arm.id, arm => arm.s);
            var errors = new List<string>();
            void Check(bool ok, string message) { if (!ok) errors.Add(message); }

            KapiolaniKeepsItsMappedJunctions();
            PunahouAndBinghamClearTheFreeway();
            WardKeepsTwoDirectionalJunctions();
            RampMatchesItsCarriageway();
            NimitzKeepsItsMappedBridge();
            ShallowRampKeepsItsConnection();
            SharedStemKeepsBothStreets();
            FreewayContinuesUnder16thAvenue();

            if (errors.Count != 0) throw new Exception(string.Join(Environment.NewLine, errors));
            return 20;

            void KapiolaniKeepsItsMappedJunctions()
            {
                const long kapiolani = 537602838, waiaka = 1352123210;
                const string inner = "osm:node:5205608469:family:road", waiakaJoin = "osm:node:12600372035:family:road";
                var kapiolaniEnds = Way(kapiolani).SelectMany(SubmissionBatches.Endpoints).ToLookup(id => id);
                Check(kapiolaniEnds[inner].Count() == 2 && kapiolaniEnds.Contains(waiakaJoin)
                    && Way(waiaka).SelectMany(SubmissionBatches.Endpoints).Contains(waiakaJoin),
                    "Kapiolani Boulevard keeps both mapped junctions and its connection to Waiaka Road");
                var report = result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries;
                Check(report.Any(e => e.Feature.Contains("osm:way:537602838", StringComparison.Ordinal)
                    && e.Reason.Contains("fallback merge would move a road end more than 20.0 m", StringComparison.Ordinal)),
                    "the Import report explains why the Kapiolani Boulevard junctions stayed separate");
                var moves = report.SelectMany(e => Regex.Matches(e.Reason, @"moved (\d+(?:\.\d+)?) m onto a merged junction")
                    .Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))).ToArray();
                Check(moves.Length > 0 && moves.Max() <= 20, "no road end moved more than 20 m onto a merged junction in Honolulu");
                Console.WriteLine(FormattableString.Invariant($"  Honolulu largest reported move onto a merged junction {moves.DefaultIfEmpty().Max():0.0} m"));
            }

            void ShallowRampKeepsItsConnection()
            {
                var ramp = Way(42118335);
                var mainline = Way(210524943);
                var junctions = ramp.SelectMany(SubmissionBatches.Endpoints)
                    .Intersect(mainline.SelectMany(SubmissionBatches.Endpoints)).ToArray();
                Check(junctions.Any(n => n.StartsWith("join-repair:", StringComparison.Ordinal)),
                    "the ramp to H201 East (osm:way:42118335) joins Moanalua Freeway at a new junction");
                Check(ramp.Length > 0 && ramp.Select(s => s.PrefabId).Distinct().Count() == 1,
                    "ramp osm:way:42118335 keeps one road type");
                Check(junctions.Any(n => mainline.Count(s => SubmissionBatches.Endpoints(s).Contains(n)) == 2),
                    "the two halves of way osm:way:210524943 continue through the new junction");
                Check(result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries.Any(e =>
                    e.Feature.Contains("osm:way:42118335") && e.Outcome == Outcome.Approximated && e.Reason.Contains("than mapped")),
                    "the report accounts for the moved ramp and its mapped source");
                const string bridgeSide = "osm:node:1834424172:family:road";
                Check(Way(903656911).Any(s => s.Level > 0), "way osm:way:903656911 remains raised above the ground ramp nearby");
                Check(Way(31983006).Any(s => s.Level == 0 && SubmissionBatches.Endpoints(s).Contains(bridgeSide))
                    && Way(32004421).Any(s => SubmissionBatches.Endpoints(s).Contains(bridgeSide)),
                    "way osm:way:31983006 retains its existing freeway junction because its replacement would run under a bridge");
            }

            void SharedStemKeepsBothStreets()
            {
                var a = Way(12214423);
                var b = Way(56630150);
                Check(a.SelectMany(SubmissionBatches.Endpoints).Intersect(b.SelectMany(SubmissionBatches.Endpoints))
                    .Any(n => n.StartsWith("join-repair:", StringComparison.Ordinal) && joins[n].Count() == 3),
                    "Monsarrat Avenue (12214423) and Kalākaua Avenue (56630150) meet at a three-arm shared-stem split");
                Check(new[] { "osm:way:12214423", "osm:way:56630150" }.All(id => result.Report.Layers.Single(l => l.Layer == Layer.Roads)
                    .Entries.Any(e => e.Feature.Contains(id) && e.Outcome == Outcome.Approximated && e.Reason.Contains("before the roads split"))),
                    "Monsarrat Avenue and Kalākaua Avenue both retain their source IDs in the shared-stem report");
            }

            void FreewayContinuesUnder16thAvenue()
            {
                var bridge = Way(32007335);
                var at = new RoadPoint(6270, -2889);
                var mainline = Way(1490872993).Concat(Way(37450547))
                    .Where(s => ErrorBlame.DistanceToPiece(s, at.X, at.Z) <= 16d).ToArray();
                Check(bridge.Any(s => s.Level > 0) && mainline.Select(s => s.SourceId).Distinct().Count() == 2
                    && mainline.All(s => s.Level == 0 && SubmissionBatches.Endpoints(s).All(n => joins[n].Any(o => o != s && o.Level == 0))),
                    "both Lunalilo Freeway carriageways keep their ground connections under the 16th Avenue bridge");
            }

            void PunahouAndBinghamClearTheFreeway()
            {
                var punahou = Way(685015808);
                var bingham = Way(1483107194);
                var west = Way(145194630);
                var east = Way(32005193);
                var freeway = west.Concat(east).ToArray();
                var site = punahou.Concat(bingham).Concat(freeway).ToArray();
                var overlaps = Clearance.Overlaps(site, ShapeModel.Widths(catalogue), terrain.HeightAt);
                var pin = roads.SourceContext!.RealToCS2(new Wgs84Coordinate(21.30051, -157.83343));
                double Gap(RoadSubmission[] upper, RoadSubmission[] lower, bool atJunction = false) => overlaps
                    .Where(o => upper.Contains(site[o.A]) && lower.Contains(site[o.B]) || upper.Contains(site[o.B]) && lower.Contains(site[o.A]))
                    .SelectMany(o => o.Samples.Where(s => !atJunction
                        || StreetScores.Distance(new RoadPoint(s.X, s.Z), new RoadPoint(pin.X, pin.Z)) <= 60).Select(s =>
                    {
                        bool a = upper.Contains(site[o.A]);
                        RoadSubmission over = site[a ? o.A : o.B], under = site[a ? o.B : o.A];
                        double below = under.Level > 0 ? under.HeightAt(a ? s.Tb : s.Ta) : a ? s.GroundB : s.GroundA;
                        return over.HeightAt(a ? s.Ta : s.Tb) - below;
                    })).DefaultIfEmpty(double.NaN).Min();

                double westGap = Gap(punahou, west), eastGap = Gap(punahou, east), binghamGap = Gap(bingham, west, atJunction: true);
                Console.WriteLine(FormattableString.Invariant($"  Punahou minimum outline gaps {westGap:F2} m / {eastGap:F2} m, Bingham {binghamGap:F2} m"));
                Check(punahou.Length > 0 && punahou.All(s => s.Level > 0 && Clearance.Elevated(s, terrain.HeightAt))
                    && westGap >= Bridges.GameClearanceMetres && eastGap >= Bridges.GameClearanceMetres
                    && binghamGap >= Clearance.UnknownNeedMetres, "Punahou and Bingham clear the freeway carriageways");
                Check(!punahou.Concat(bingham).Concat(Way(63060170)).SelectMany(SubmissionBatches.Endpoints)
                    .Intersect(freeway.SelectMany(SubmissionBatches.Endpoints)).Any(), "Punahou and Bingham share no freeway mainline node");
                Check(Way(63060170).Any(s => s.Level > 0) && new[] { 1351679834L, 1351679835, 12200556 }.All(id =>
                    Way(id).Any(s => SubmissionBatches.Endpoints(s).Any(n => joins[n].Any(p => p.Name == "Punahou Street")))),
                    "Punahou keeps its raised approach and mapped ramp joins");
            }

            void WardKeepsTwoDirectionalJunctions()
            {
                const string north = "osm:node:525338406:family:road", south = "osm:node:110621061:family:road";
                var ward = Way(1114829467);
                var arms = joins[north].Concat(joins[south]).Distinct().ToArray();
                var nets = GameShape.Nets(catalogue, FoldRepair.DefaultNodeOffsetMetres);
                int folds = GameShape.Predict(arms, nets, null, terrain.HeightAt).Count(f => f.Node == north || f.Node == south);
                Console.WriteLine($"  Ward directional junctions {joins[north].Count()} / {joins[south].Count()} arms, crossing connector {ward.Length} pieces, {folds} predicted junction folds");
                Check(ward.Any(s => s.Level == 0 && s.StartEndpoint == north && s.EndEndpoint == south
                    && RoadsFinish.LengthOf(s) >= s.MinimumLengthMetres) && joins[north].Count() == 4
                    && joins[south].Count() == 5 && Way(1351914763).Any(s => s.Level == 0),
                    "Ward keeps both directional junctions and the two mapped connectors");
                Check(ward.All(s => WithinSourceNode(s.StartEndpoint, s.Start) && WithinSourceNode(s.EndEndpoint, s.End)),
                    "Ward junctions stay within 10 m of the mapped nodes");
            }

            void RampMatchesItsCarriageway()
            {
                var ramp = Way(12201237).Single(s => joins[s.EndEndpoint].Any(p => p.SourceId == "osm:way:37450547"));
                var receiving = Way(37450547).Single(s => s.StartEndpoint == ramp.EndEndpoint);
                var incoming = Way(37450547).Single(s => s.EndEndpoint == ramp.EndEndpoint);
                double angle = 180 - GroundRoadRecovery.Angle(ramp, receiving, ramp.EndEndpoint);
                double gradeBreak = Math.Abs(Grade(ramp, 0.75, 1) - Grade(receiving, 0, 0.25));
                Console.WriteLine(FormattableString.Invariant($"  H-1 ramp tangent break {angle:F1} degrees, grade break {100 * gradeBreak:F1} percentage points"));
                Check(angle <= 15 && gradeBreak <= 0.02 && ramp.Level == receiving.Level
                    && ramp.End.Equals(receiving.Start) && receiving.Start.Equals(incoming.End), "H-1 ramp joins the receiving carriageway with a smooth tangent and grade");
                var types = catalogue.Types.ToLookup(t => t.PrefabId);
                Check(new[] { incoming, receiving }.All(s => types[s.PrefabId].Any(t => t.OneWay && t.ForwardLanes >= 3))
                    && types[ramp.PrefabId].Any(t => t.OneWay && t.ForwardLanes >= 1), "H-1 keeps the receiving lanes and the directed on-ramp");
            }

            void NimitzKeepsItsMappedBridge()
            {
                var nimitz = Way(43120925);
                var feature = result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries
                    .Single(e => e.Feature.StartsWith("road osm:way:43120925 ", StringComparison.Ordinal));
                Console.WriteLine($"  Nimitz mapped bridge {nimitz.Length} pieces, {feature.Outcome} {feature.Reason}");
                Check(nimitz.Length > 0 && nimitz.All(s => s.Level > 0) && nimitz.Any(s => Clearance.Elevated(s, terrain.HeightAt))
                    && nimitz.SelectMany(s => s.Crossings).Any(c => c.Beneath == RoadCrossing.Water && c.ClearanceMetres >= Bridges.GameClearanceMetres)
                    && feature.Outcome != Outcome.Skipped, "Nimitz mapped bridge is planned as an elevated crossing over water");
            }

            bool WithinSourceNode(string endpoint, RoadPoint at)
            {
                var mapped = roads.SourceContext!.LocalToCS2(roads.SourceGraph!.GetNode(endpoint).Coordinate);
                return StreetScores.Distance(new RoadPoint(mapped.X, mapped.Z), at) <= StreetScores.MaximumEndMove;
            }

            double Grade(RoadSubmission s, double a, double b)
            {
                RoadPoint from = RoadsFinish.PointAt(s, a), to = RoadsFinish.PointAt(s, b);
                return (terrain.HeightAt(to.X, to.Z) - terrain.HeightAt(from.X, from.Z)) / StreetScores.Distance(from, to);
            }
        }
    }
}
