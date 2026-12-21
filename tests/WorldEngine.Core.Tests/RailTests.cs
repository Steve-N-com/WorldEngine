using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The Rail Layer (#58 railway tracks, #59 tram tracks): the game's track types in the
    /// catalogue, which source tracks are built and which are skipped, and the four places.
    /// </summary>
    internal static class RailTests
    {
        private static int _checks;

        public static async Task<int> Run()
        {
            _checks = 0;
            CatalogueListsTrackTypes();
            BuildingRoadsAreNeverStreets();
            RailIsAppliedAfterTheRoads();
            await StreetTramDoesNotWidenARoadBuilderBlock();
            await TramTrackEndJoinsTheStreetTramEnd();
            await LightRailAndTramShareTheirNode();
            await DoubleTrackTwinLeavingJoinsItsContinuation();
            await PairingPreservesTheThroughTrack(false);
            await PairingPreservesTheThroughTrack(true);
            await TrackPieceEndsKeepOutOfRoads();
            await StandaloneTramTrackRunsItsMappedDirection();
            await ParallelTramTracksPairByDirection();
            await PairedLightRailBesideARamp();
            await StreetTramTracksFollowTheMappedDirections();
            await DavisMainLineIsOneContinuousTrack();
            await TramsRunOnTheirStreets(TestPlaces.Amsterdam, 200);
            await TramsRunOnTheirStreets(TestPlaces.SanFrancisco, 20);
            await TramsRunOnTheirStreets(TestPlaces.Innsbruck, 20);
            await TreesKeepClearOfTracks();
            Console.WriteLine("Rail tests: PASS (" + _checks + ")");
            return _checks;
        }

        private const string Header = "format\tworldengine-road-catalogue/1\ngame\t1.6.4f1\n";
        private const string Road = "road\tprefab=RoadPrefab:Small Road\twidth=16\tforward=1\tbackward=1\toneway=0\thighway=0\tground=1\tupgrade=0\tbus=?\ttram=?\tbike=?\tparking=?\tminEdge=0\n";
        private const string Track = "track\tprefab=TrackPrefab:Double Train Track\twidth=12\tkind=train\ttracks=2\toneway=0\tground=1\tupgrade=0\tminEdge=0\theight=0..4\n";

        private static void CatalogueListsTrackTypes()
        {
            RoadCatalogue catalogue = RoadCatalogue.Parse(Header + Road + Track);
            TrackType track = catalogue.Tracks.Single();
            Check(track.PrefabId == "TrackPrefab:Double Train Track" && track.WidthMeters == 12 && track.Kind == TrackKind.Train && track.Tracks == 2 && !track.OneWay
                && track.BuildsOnGround && !track.UpgradeOnly && track.MinimumEdgeLengthMeters == 0 && track.Height!.Value.Max == 4, "a track record is read with its kind, tracks and width");
            Check(RoadCatalogue.Parse(catalogue.ToText()).ToText() == catalogue.ToText(), "a catalogue with tracks reads back unchanged");
            Check(RoadCatalogue.Parse(Header + Road).Tracks.Count == 0, "an older export without tracks lists none");
            Check(catalogue.Types.Single().TramTracks == null, "a road without the tramTracks field may or may not carry tram tracks");
            Check(RoadCatalogue.Parse(Header + Road.Replace("\n", "\ttramTracks=1\n")).Types.Single().TramTracks == true, "a road the game lets carry tram tracks says so");
            Fails(() => RoadCatalogue.Parse(Header + Road + Track.Replace("kind=train", "kind=monorail")), "track kind 'monorail'", "an unknown track kind");
        }

        /// <summary>
        /// Public issue 5: a ports add-on brought harbour gate roads into the game's list, and they were
        /// picked for ordinary town streets. A road that belongs to a building is never a street.
        /// </summary>
        private static void BuildingRoadsAreNeverStreets()
        {
            string gate = Road.Replace("Small Road", "HarborGateRoad01").Replace("width=16", "width=14");
            string gateOneWay = Road.Replace("Small Road", "HarborGateRoadOneway02").Replace("backward=1", "backward=0").Replace("oneway=0", "oneway=1").Replace("width=16", "width=14");
            RoadCatalogue catalogue = RoadCatalogue.Parse(Header + gate + gateOneWay + Road);
            Check(catalogue.Types.Where(t => t.PrefabId.Contains("Harbor")).All(t => RoadTypeFamilies.Of(t) == RoadTypeFamily.Special),
                "harbour gate roads are told apart from streets");
            Check(RoadTypeFamilies.Of(catalogue.Types.Single(t => t.PrefabId.EndsWith("Small Road"))) == RoadTypeFamily.Street, "an ordinary small road is still a street");
            foreach (RoadClass roadClass in Enum.GetValues(typeof(RoadClass)))
                foreach (RoadDirection direction in new[] { RoadDirection.TwoWay, RoadDirection.OneWay })
                    Check(catalogue.Find(roadClass, direction)?.Best.PrefabId.Contains("Harbor") != true, "no " + roadClass + " " + direction + " road is built as a harbour gate road");
            Check(catalogue.Find(RoadClass.Residential, RoadDirection.TwoWay)?.Best.PrefabId == "RoadPrefab:Small Road", "a residential street takes the small road");
            Check(RoadCatalogue.Parse(Header + gate + gateOneWay).Find(RoadClass.Residential, RoadDirection.OneWay) == null, "with only harbour gate roads on offer a street has no type");
        }

        private static void RailIsAppliedAfterTheRoads()
        {
            var order = ImportPlan.ApplyOrder.ToList();
            Check(order.IndexOf(Layer.Roads) < order.IndexOf(Layer.Rail) && order.IndexOf(Layer.Rail) < order.IndexOf(Layer.Trees),
                "rail is applied after the roads and before the trees: " + string.Join(", ", order));
        }

        private static async Task StreetTramDoesNotWidenARoadBuilderBlock()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm().Node(1, -190, 0).Node(2, 0, 0).Node(3, 190, 0)
                .Way(10, new[] { ("highway", "primary"), ("name", "Market Street"), ("lanes", "2") }, 1, 2, 3)
                .Way(20, new[] { ("railway", "tram"), ("name", "Tram") }, 1, 2, 3);
            RoadType custom = LocalBuilderType();
            RoadCatalogue catalogue = FixtureCatalogue().WithRoadBuilderTypes(new[] { custom });
            ImportResult before = await osm.PlanAllAsync(catalogue);
            Check(before.Plan.Roads!.Submissions.All(s => s.PrefabId == custom.PrefabId), "the street would otherwise select Road Builder");
            ImportResult after = await osm.PlanAllAsync(catalogue, Layer.Rail);
            RoadSubmission[] street = after.Plan.Roads!.Submissions.ToArray();
            Check(street.Length > 1 && street.All(s => s.PrefabId == custom.PrefabId),
                "planning a street tram does not replace a 10 m Road Builder street with a 16 m stock road");
            Check(street.All(s => s.TramTracks == RoadTramTracks.Both && s.RetryParts.All(p => p.PrefabId == s.PrefabId && p.TramTracks == s.TramTracks)),
                "all pieces carrying the tram and their retry parts keep both track directions");
            Check(after.Plan.Rail!.Tracks.Submissions.Count == 0,
                "a mapped street tram that follows the whole block does not also add standalone track");

            // Ticket 178: with its tram variants measured, the block takes the variant with tram tracks in both directions.
            RoadType Variant(string suffix, bool forward, bool backward) => new RoadType(custom.PrefabId.Replace(".v2", suffix + ".v2", StringComparison.Ordinal),
                10, 1, 1, false, false, true, false, 0, 0, 0, 0, 0, tramTracks: true, isRoadBuilder: true, sidewalks: 2,
                builtInTramForward: forward, builtInTramBackward: backward, tramVariantOf: custom.PrefabId);
            RoadType both = Variant("-tram", true, true);
            RoadCatalogue withVariants = FixtureCatalogue().WithRoadBuilderTypes(new[] { custom, both, Variant("-tram-forward", true, false), Variant("-tram-backward", false, true) });
            Check((await osm.PlanAllAsync(withVariants)).Plan.Roads!.Submissions.All(s => s.PrefabId == custom.PrefabId),
                "without tram the street keeps its plain Road Builder type");
            ImportResult tram = await osm.PlanAllAsync(withVariants, Layer.Rail);
            RoadSubmission[] tramStreet = tram.Plan.Roads!.Submissions.ToArray();
            Check(tramStreet.Length == street.Length && tramStreet.All(s => s.PrefabId == both.PrefabId && s.TramTracks == RoadTramTracks.Both
                && s.RetryParts.All(p => p.PrefabId == s.PrefabId && p.TramTracks == s.TramTracks)),
                "the street block and its retry parts take the 10 m Road Builder tram variant with tracks both ways");
            Check(tram.Plan.Rail!.Tracks.Submissions.Count == 0 && tram.Report.Layers.Single(l => l.Layer == Layer.Rail).Entries
                .Any(e => e.Reason.Contains("changed from " + custom.PrefabId + " to " + both.PrefabId, StringComparison.Ordinal)),
                "no standalone track is added and the report names the type change");
        }

        // Ticket 181: light rail and tram are both built as tram track; where a light rail way meets a tram way the two pieces share one endpoint.
        private static async Task LightRailAndTramShareTheirNode()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm().Node(1, -300, 0).Node(2, 0, 0).Node(3, 300, 0)
                .Way(30, new[] { ("railway", "light_rail") }, 1, 2)
                .Way(31, new[] { ("railway", "tram") }, 2, 3);
            ImportResult result = await osm.PlanAllAsync(FixtureCatalogue(), Layer.Rail);
            string[] ids = result.Plan.Rail!.Tracks.Submissions.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).Where(id => id.StartsWith("rail:osm:node:2:", StringComparison.Ordinal)).ToArray();
            Check(ids.Length == 2 && ids.Distinct().Count() == 1, "the light rail piece and the tram piece share the endpoint at their common node: " + string.Join(", ", ids));
        }

        // Ticket 181: a single track merged into its twin's double track, where it leaves the twin and goes on, is built on its own from
        // where the two stop running side by side, joined to the double track, so the track it goes on to keeps its mapped end.
        private static async Task PairingPreservesTheThroughTrack(bool reverse)
        {
            // A parallel track covers only the short section between two switches.
            var rail = new[] { ("railway", "rail") };
            var osm = new RoadsCleanupTests.SyntheticOsm().Node(1, -200, 0).Node(2, 0, 0).Node(3, 11.3, 0).Node(4, 200, 0)
                .Node(5, -100, 4).Node(6, -10, 4).Node(7, 150, 60).Node(8, -25, -4).Node(9, 40, -4)
                .Way(10, rail, reverse ? new long[] { 4, 3, 2, 1 } : new long[] { 1, 2, 3, 4 }).Way(20, rail, 5, 6, 2).Way(30, rail, 3, 7).Way(40, rail, 8, 9);
            var result = await osm.PlanAllAsync(FixtureCatalogue(), Layer.Rail);
            var tracks = result.Plan.Rail!.Tracks.Submissions;
            var through = tracks.Where(s => s.SourceId == "osm:way:10").ToArray();
            Check(through.Any(s => s.EndEndpoint.StartsWith("rail:osm:node:3:", StringComparison.Ordinal))
                && through.Any(s => s.StartEndpoint.StartsWith("rail:osm:node:3:", StringComparison.Ordinal)),
                "the same mapped line reaches the surviving switch from both sides: " + string.Join(", ", through.Select(s => s.StartEndpoint + " to " + s.EndEndpoint)));
            Check(!tracks.Where(s => s.SourceId == "osm:way:40").SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint })
                .Intersect(through.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint })).Any(), "the nearby parallel line stays separate");
        }

        private static async Task DoubleTrackTwinLeavingJoinsItsContinuation()
        {
            var osm = new RoadsCleanupTests.SyntheticOsm().Node(51, -400, 0).Node(52, 370, 0)
                .Node(61, -400, 4).Node(62, 300, 4).Node(63, 330, 12).Node(64, 360, 20).Node(71, 600, 100)
                .Way(50, new[] { ("railway", "rail") }, 51, 52)
                .Way(60, new[] { ("railway", "rail") }, 61, 62, 63, 64)
                .Way(70, new[] { ("railway", "rail") }, 64, 71);
            ImportResult result = await osm.PlanAllAsync(FixtureCatalogue(), Layer.Rail);
            RoadSubmission[] pieces = result.Plan.Rail!.Tracks.Submissions.ToArray();
            var uses = pieces.SelectMany(s => new[] { (Id: s.StartEndpoint, At: s.Start), (Id: s.EndEndpoint, At: s.End) }).ToArray();
            var at64 = uses.Where(u => u.Id.StartsWith("rail:osm:node:64:", StringComparison.Ordinal)).ToArray();
            Check(pieces.Any(s => s.PrefabId.Contains("Double", StringComparison.Ordinal)), "the two side by side single tracks are one double track");
            Check(at64.Length == 2 && at64.All(u => Math.Abs(u.At.X - 360) < 0.01 && Math.Abs(u.At.Z - 20) < 0.01),
                "the continuing track keeps its mapped start and shares it with the twin's own piece: " + string.Join(", ", at64.Select(u => u.Id + " " + u.At)));
            Check(uses.Where(u => u.Id.StartsWith("rail:join:", StringComparison.Ordinal)).GroupBy(u => u.Id).Any(g => g.Count() == 3),
                "the twin's own piece joins the double track at a switch");
        }

        // Ticket 181: a place where two track pieces meet inside a road with no level crossing mapped there is moved along the
        // track, at most 10 m, out of the road; the game would otherwise join both pieces to the road's node.
        private static async Task TrackPieceEndsKeepOutOfRoads()
        {
            RoadCatalogue catalogue = FixtureCatalogue();
            var road = new RoadsCleanupTests.SyntheticOsm().Node(11, 0, 0).Node(12, 0, -190).Way(10, new[] { ("highway", "primary"), ("name", "Market Street") }, 11, 12);
            string prefab = (await road.PlanAllAsync(catalogue)).Plan.Roads!.Submissions.First().PrefabId;
            double roadHalf = catalogue.Types.First(t => t.PrefabId == prefab).WidthMeters / 2;
            double trackHalf = catalogue.Tracks.Where(t => t.Kind == TrackKind.Train && t.BuildsOnGround && !t.UpgradeOnly && t.Tracks == 1 && !t.OneWay).OrderBy(t => t.WidthMeters).First().WidthMeters / 2;
            double reach = roadHalf + trackHalf + 1.5;

            async Task<(RoadSubmission[] Pieces, (string Id, RoadPoint At)[] Joint, string Notes)> Plan(double z)
            {
                var osm = new RoadsCleanupTests.SyntheticOsm().Node(11, 0, 0).Node(12, 0, -190).Node(21, -200, z).Node(22, 0, z).Node(23, 200, z)
                    .Way(10, new[] { ("highway", "primary"), ("name", "Market Street") }, 11, 12)
                    .Way(40, new[] { ("railway", "rail") }, 21, 22)
                    .Way(41, new[] { ("railway", "rail") }, 22, 23);
                ImportResult result = await osm.PlanAllAsync(catalogue, Layer.Rail);
                RoadSubmission[] pieces = result.Plan.Rail!.Tracks.Submissions.ToArray();
                var joint = pieces.SelectMany(s => new[] { (Id: s.StartEndpoint, At: s.Start), (Id: s.EndEndpoint, At: s.End) }).Where(u => u.Id.StartsWith("rail:osm:node:22:", StringComparison.Ordinal)).ToArray();
                return (pieces, joint, string.Join(" | ", result.Report.Layers.Single(l => l.Layer == Layer.Rail).Notes));
            }

            (RoadSubmission[] pieces, var joint, string notes) = await Plan(reach - 2);
            double moved = joint.Length == 0 ? 0 : Math.Abs(joint[0].At.X);
            Check(joint.Length == 2 && joint[0].At.X == joint[1].At.X && joint[0].At.Z == joint[1].At.Z, "the two pieces still meet at one point");
            Check(moved > 0 && moved <= 10.0001 && Math.Abs(joint[0].At.Z - (reach - 2)) < 0.01 && Math.Sqrt(moved * moved + joint[0].At.Z * joint[0].At.Z) >= reach - 0.01,
                "where they meet is moved " + moved.ToString("0.0", CultureInfo.InvariantCulture) + " m along the track, clear of the road's end");
            Check(pieces.All(s => new[] { s.Start, s.Control1, s.Control2, s.End }.All(q => Math.Abs(q.Z - (reach - 2)) < 0.01)), "the track itself is not moved");
            Check(notes.Contains("1 moved along their track", StringComparison.Ordinal), "the Rail Layer counts the moved end: " + notes);

            (_, var deep, string deepNotes) = await Plan(1);
            Check(deep.Length == 2 && deep.All(u => Math.Abs(u.At.X) < 0.01 && Math.Abs(u.At.Z - 1) < 0.01) && deepNotes.Contains("1 left there", StringComparison.Ordinal),
                "an end with no clear place within 10 m stays where it is mapped and is counted: " + deepNotes);
        }

        // Decision of 2026-11-26: an open tram track end within 10 m of the end of a street's tram tracks moves onto it.
        private static async Task TramTrackEndJoinsTheStreetTramEnd()
        {
            async Task<(ImportResult Result, RoadPoint Node, RoadSubmission[] Track)> Plan(double x, double z, bool oneWayStreet, bool trackArrives, params (string, string)[] depot)
            {
                var osm = new RoadsCleanupTests.SyntheticOsm().Node(1, -190, 0).Node(2, 0, 0).Node(3, 190, 0).Node(6, 0, -190).Node(4, x, z).Node(5, 150, 150)
                    .Way(10, new[] { ("highway", "primary"), ("name", "Market Street") }, 1, 2, 3)
                    .Way(12, new[] { ("highway", "secondary"), ("name", "Side Street") }, 2, 6)
                    .Way(20, oneWayStreet ? new[] { ("railway", "tram"), ("oneway", "yes") } : new[] { ("railway", "tram") }, 1, 2)
                    .Way(21, new[] { ("railway", "tram"), ("name", "Depot Line") }.Concat(depot).ToArray(), trackArrives ? new long[] { 5, 4 } : new long[] { 4, 5 });
                ImportResult result = await osm.PlanAllAsync(FixtureCatalogue(), Layer.Rail);
                RoadSubmission[] tram = result.Plan.Roads!.Submissions.Where(s => s.TramTracks != RoadTramTracks.None).ToArray();
                Check(tram.Length > 0 && result.Plan.Roads.Submissions.Any(s => s.TramTracks == RoadTramTracks.None), "Market Street carries the tram tracks up to the junction only");
                RoadPoint node = tram.SelectMany(s => new[] { s.Start, s.End }).OrderBy(p => p.X * p.X + p.Z * p.Z).First();
                return (result, node, result.Plan.Rail!.Tracks.Submissions.ToArray());
            }
            bool At(RoadPoint a, RoadPoint b) => a.X == b.X && a.Z == b.Z;
            ReportEntry Line(ImportResult r) => r.Report.Layers.Single(l => l.Layer == Layer.Rail).Entries.Single(e => e.Feature.StartsWith("railway osm:way:21 ", StringComparison.Ordinal));
            string Note(ImportResult r) => string.Join(" | ", r.Report.Layers.Single(l => l.Layer == Layer.Rail).Notes);

            (ImportResult near, RoadPoint node, RoadSubmission[] track) = await Plan(6, 5, false, false);
            Check(track.Length > 0 && track.Count(s => At(s.Start, node) || At(s.End, node)) == 1 && track.Any(s => s.StartEndpoint.StartsWith("rail:street:", StringComparison.Ordinal)),
                "the open track end 7.8 m off the street's tram tracks starts exactly on the road's node");
            Check(track.Any(s => Math.Abs(s.End.X - 150) < 0.01 && Math.Abs(s.End.Z - 150) < 0.01) || track.Any(s => Math.Abs(s.Start.X - 150) < 0.01 && Math.Abs(s.Start.Z - 150) < 0.01),
                "its other end stays where it is mapped");
            Check(Line(near).Outcome == Outcome.Approximated && Line(near).Reason.Contains("its end was moved 7.8 m onto the street's tram tracks", StringComparison.Ordinal),
                "the report says the track's end was moved and how far: " + Line(near).Reason);
            Check(Note(near).Contains("1 moved onto it", StringComparison.Ordinal), "the Rail Layer counts the moved end: " + Note(near));

            (ImportResult far, _, RoadSubmission[] farTrack) = await Plan(9, 8, false, false);
            Check(!farTrack.Any(s => s.StartEndpoint.StartsWith("rail:street:", StringComparison.Ordinal) || s.EndEndpoint.StartsWith("rail:street:", StringComparison.Ordinal))
                && !Line(far).Reason.Contains("its end was moved", StringComparison.Ordinal), "an end 12 m away stays open");

            (ImportResult against, _, RoadSubmission[] againstTrack) = await Plan(6, 5, true, true);
            Check(!againstTrack.Any(s => s.EndEndpoint.StartsWith("rail:street:", StringComparison.Ordinal)) && !Line(against).Reason.Contains("its end was moved", StringComparison.Ordinal)
                && Note(against).Contains("1 a one-way track against the direction of the street's tram tracks", StringComparison.Ordinal),
                "a one-way track arriving where the street's one-way tram tracks also arrive is not moved: " + Note(against));
            (ImportResult along, RoadPoint alongNode, RoadSubmission[] alongTrack) = await Plan(6, 5, true, false);
            Check(alongTrack.Any(s => At(s.Start, alongNode) && s.StartEndpoint.StartsWith("rail:street:", StringComparison.Ordinal)) && Line(along).Reason.Contains("its end was moved", StringComparison.Ordinal),
                "a one-way track leaving where the street's one-way tram tracks arrive is moved onto them");

            // Ticket 179: the depot line's mapped direction decides, not the way it is drawn.
            (ImportResult mappedAgainst, _, RoadSubmission[] mappedAgainstTrack) = await Plan(6, 5, true, false, ("railway:preferred_direction", "backward"));
            Check(!mappedAgainstTrack.Any(s => s.StartEndpoint.StartsWith("rail:street:", StringComparison.Ordinal) || s.EndEndpoint.StartsWith("rail:street:", StringComparison.Ordinal))
                && Note(mappedAgainst).Contains("1 a one-way track against the direction of the street's tram tracks", StringComparison.Ordinal),
                "a track drawn leaving but mapped to run backward arrives where the street's one-way tram tracks arrive and is not moved: " + Note(mappedAgainst));
            (ImportResult mappedAlong, RoadPoint mappedNode, RoadSubmission[] mappedAlongTrack) = await Plan(6, 5, true, true, ("railway:preferred_direction", "backward"));
            Check(mappedAlongTrack.Any(s => At(s.Start, mappedNode) && s.StartEndpoint.StartsWith("rail:street:", StringComparison.Ordinal)) && Line(mappedAlong).Reason.Contains("its end was moved", StringComparison.Ordinal),
                "a track drawn arriving but mapped to run backward leaves the street's one-way tram tracks and is moved onto them");
        }

        // Ticket 179: railway:preferred_direction (forward, backward, both) gives a tram or light rail track its direction; oneway still wins.
        private static async Task StandaloneTramTrackRunsItsMappedDirection()
        {
            async Task<(RoadSubmission[] Track, ReportEntry Line)> Single(string value, params (string, string)[] tags)
            {
                var osm = new RoadsCleanupTests.SyntheticOsm().Node(1, -190, 0).Node(2, 190, 0).Node(4, -150, 300).Node(5, 150, 300)
                    .Way(10, new[] { ("highway", "primary"), ("name", "Market Street") }, 1, 2)
                    .Way(21, new[] { ("railway", value) }.Concat(tags).ToArray(), 4, 5);
                ImportResult r = await osm.PlanAllAsync(FixtureCatalogue(), Layer.Rail);
                return (r.Plan.Rail!.Tracks.Submissions.ToArray(), Entry(r, 21));
            }
            bool East(RoadSubmission[] t) => t.Length > 0 && t.All(s => s.PrefabId == "TrackPrefab:Oneway Tram Track" && s.End.X > s.Start.X);
            bool West(RoadSubmission[] t) => t.Length > 0 && t.All(s => s.PrefabId == "TrackPrefab:Oneway Tram Track" && s.End.X < s.Start.X);

            var forward = await Single("tram", ("railway:preferred_direction", "forward"));
            Check(East(forward.Track) && forward.Line.Outcome == Outcome.Built, "a tram track mapped forward is a one-way track in its drawn direction, built as mapped: " + forward.Line.Reason);
            var backward = await Single("tram", ("railway:preferred_direction", "backward"));
            Check(West(backward.Track) && backward.Line.Outcome == Outcome.Built, "a tram track mapped backward runs against its drawn direction: " + backward.Line.Reason);
            var light = await Single("light_rail", ("railway:preferred_direction", "backward"));
            Check(West(light.Track) && light.Line.Reason == "light rail built as tram track", "a light rail track mapped backward runs against its drawn direction: " + light.Line.Reason);
            var both = await Single("tram", ("railway:preferred_direction", "both"));
            Check(East(both.Track) && both.Line.Outcome == Outcome.Approximated && both.Line.Reason.Contains("built one-way: the game has no two-way single tram track", StringComparison.Ordinal)
                && !both.Line.Reason.Contains("not mapped", StringComparison.Ordinal), "a tram track mapped both ways is built one-way as drawn and says why: " + both.Line.Reason);
            var unmapped = await Single("tram");
            Check(East(unmapped.Track) && unmapped.Line.Outcome == Outcome.Approximated && unmapped.Line.Reason.Contains("its direction is not mapped", StringComparison.Ordinal),
                "a tram track without a mapped direction is built one-way as drawn and says its direction is not mapped: " + unmapped.Line.Reason);
            var other = await Single("tram", ("railway:preferred_direction", "sideways"));
            Check(East(other.Track) && other.Line.Reason.Contains("its direction is not mapped", StringComparison.Ordinal), "another preferred_direction value is ignored: " + other.Line.Reason);
            var oneway = await Single("tram", ("oneway", "yes"), ("railway:preferred_direction", "backward"));
            Check(East(oneway.Track) && oneway.Line.Outcome == Outcome.Built, "oneway wins over railway:preferred_direction: " + oneway.Line.Reason);
        }

        // Ticket 179: two single tracks side by side are one double track only when they do not run the same way.
        private static async Task PairedLightRailBesideARamp()
        {
            async Task<RoadSubmission[]> Plan(double other)
            {
                var osm = new RoadsCleanupTests.SyntheticOsm()
                    .Node(1, -30, 0).Node(2, 30, 0).Node(3, -160, 9).Node(4, 160, 9)
                    .Node(5, -145, other).Node(6, 145, other)
                    .Way(10, new[] { ("highway", "motorway_link"), ("lanes", "2"), ("oneway", "yes") }, 1, 2)
                    .Way(21, new[] { ("railway", "light_rail") }, 3, 4)
                    .Way(22, new[] { ("railway", "light_rail") }, 6, 5);
                ImportResult result = await osm.PlanAllAsync(FixtureCatalogue(), Layer.Rail);
                return result.Plan.Rail!.Tracks.Submissions.OrderBy(s => s.Start.X).ToArray();
            }
            var clear = await Plan(14);
            Check(clear.Length == 2 && clear[0].End.Z > 10 && clear[0].End.Z <= 14.01 && clear[0].End.Z == clear[1].Start.Z,
                "paired light rail uses the clear side of its own corridor beside a ramp");
            Check(Math.Abs(clear[0].Start.Z - 9) < 0.01 && Math.Abs(clear[1].End.Z - 9) < 0.01, "both track ends stay mapped");
            var blocked = await Plan(4);
            Check(blocked.Length == 2 && Math.Abs(blocked[0].End.Z - 9) < 0.01, "no shift when the second alignment also overlaps");
        }

        private static async Task ParallelTramTracksPairByDirection()
        {
            async Task<(RoadSubmission[] Track, ImportResult Result)> Twin((string, string)[] a, bool aEast, (string, string)[] b, bool bEast)
            {
                var osm = new RoadsCleanupTests.SyntheticOsm().Node(1, -190, 0).Node(2, 190, 0)
                    .Node(4, -150, 300).Node(5, 150, 300).Node(6, -150, 304).Node(7, 150, 304)
                    .Way(10, new[] { ("highway", "primary"), ("name", "Market Street") }, 1, 2)
                    .Way(21, new[] { ("railway", "tram") }.Concat(a).ToArray(), aEast ? new long[] { 4, 5 } : new long[] { 5, 4 })
                    .Way(22, new[] { ("railway", "tram") }.Concat(b).ToArray(), bEast ? new long[] { 6, 7 } : new long[] { 7, 6 });
                ImportResult r = await osm.PlanAllAsync(FixtureCatalogue(), Layer.Rail);
                return (r.Plan.Rail!.Tracks.Submissions.ToArray(), r);
            }
            (string, string)[] F = { ("railway:preferred_direction", "forward") }, B = { ("railway:preferred_direction", "backward") },
                Both = { ("railway:preferred_direction", "both") }, None = Array.Empty<(string, string)>();
            bool Paired((RoadSubmission[] Track, ImportResult Result) t) => t.Track.Length > 0 && t.Track.All(s => s.PrefabId == "TrackPrefab:Double Tram Track")
                && (Entry(t.Result, 21).Reason + Entry(t.Result, 22).Reason).Contains("built as one double track with it", StringComparison.Ordinal);

            Check(Paired(await Twin(F, true, F, false)), "two tracks mapped forward and drawn opposite ways are one double track");
            Check(Paired(await Twin(F, true, B, true)), "a track mapped forward beside one drawn the same way but mapped backward is one double track");
            Check(Paired(await Twin(None, true, None, true)), "two tracks without a mapped direction are one double track, as before");
            Check(Paired(await Twin(F, true, None, true)), "a track mapped forward beside one without a mapped direction is one double track");
            Check(Paired(await Twin(F, true, Both, true)), "a track mapped forward beside one mapped both ways is one double track");
            var same = await Twin(F, true, B, false);
            Check(same.Track.Length > 0 && same.Track.All(s => s.PrefabId == "TrackPrefab:Oneway Tram Track" && s.End.X > s.Start.X)
                && same.Track.Count(s => s.Start.Z < 302) > 0 && same.Track.Count(s => s.Start.Z > 302) > 0
                && !(Entry(same.Result, 21).Reason + Entry(same.Result, 22).Reason).Contains("double track", StringComparison.Ordinal),
                "two tracks side by side both running east stay two one-way tracks: " + Entry(same.Result, 22).Reason);
        }

        // Ticket 179: a street piece carries tram tracks in the directions the tracks along it are mapped to run, relative to the piece.
        private static async Task StreetTramTracksFollowTheMappedDirections()
        {
            async Task<RoadSubmission[]> Street(bool oneWayStreet, (string, string)[] south, bool southEast, (string, string)[]? north, bool northEast, RoadCatalogue? catalogue = null)
            {
                var street = new List<(string, string)> { ("highway", "primary"), ("name", "Market Street"), ("lanes", "2") };
                if (oneWayStreet) street.Add(("oneway", "yes"));
                var osm = new RoadsCleanupTests.SyntheticOsm().Node(1, -190, 0).Node(2, 0, 0).Node(3, 190, 0)
                    .Node(4, -190, -2).Node(5, 0, -2).Node(6, 190, -2).Node(7, -190, 2).Node(8, 0, 2).Node(9, 190, 2)
                    .Way(10, street.ToArray(), 1, 2, 3)
                    .Way(21, new[] { ("railway", "tram") }.Concat(south).ToArray(), southEast ? new long[] { 4, 5, 6 } : new long[] { 6, 5, 4 });
                if (north != null) osm.Way(22, new[] { ("railway", "tram") }.Concat(north).ToArray(), northEast ? new long[] { 7, 8, 9 } : new long[] { 9, 8, 7 });
                ImportResult r = await osm.PlanAllAsync(catalogue ?? FixtureCatalogue(), Layer.Rail);
                RoadSubmission[] pieces = r.Plan.Roads!.Submissions.ToArray();
                Check(pieces.Length > 0 && pieces.All(s => s.End.X > s.Start.X), "Market Street keeps its drawn direction");
                return pieces;
            }
            (string, string)[] F = { ("railway:preferred_direction", "forward") }, B = { ("railway:preferred_direction", "backward") };
            bool All(RoadSubmission[] p, RoadTramTracks t) => p.All(s => s.TramTracks == t);

            Check(All(await Street(false, F, true, F, false), RoadTramTracks.Both), "a two-way street with two tracks mapped opposite ways carries tram tracks both ways");
            Check(All(await Street(false, F, true, null, false), RoadTramTracks.Forward), "a two-way street with one track mapped in its direction carries a forward tram track only");
            Check(All(await Street(false, B, true, null, false), RoadTramTracks.Backward), "a track drawn along the street but mapped backward is a backward tram track");
            Check(All(await Street(false, Array.Empty<(string, string)>(), true, null, false), RoadTramTracks.Both), "a track without a mapped direction still gives tram tracks both ways");
            Check(All(await Street(true, F, true, null, false), RoadTramTracks.Forward), "a one-way street with a track mapped in its direction carries it forward");
            RoadSubmission[] against = await Street(true, F, false, null, false);
            Check(All(against, RoadTramTracks.Backward), "a track mapped against a one-way street is a backward tram track; the street is not flipped");

            // Road Builder streets take the tram variant for the mapped directions.
            RoadType custom = LocalBuilderType();
            RoadType Variant(string suffix, bool forward, bool backward) => new RoadType(custom.PrefabId.Replace(".v2", suffix + ".v2", StringComparison.Ordinal),
                10, 1, 1, false, false, true, false, 0, 0, 0, 0, 0, tramTracks: true, isRoadBuilder: true, sidewalks: 2,
                builtInTramForward: forward, builtInTramBackward: backward, tramVariantOf: custom.PrefabId);
            RoadCatalogue withVariants = FixtureCatalogue().WithRoadBuilderTypes(new[] { custom, Variant("-tram", true, true), Variant("-tram-forward", true, false), Variant("-tram-backward", false, true) });
            string Type(RoadSubmission[] p) => p.Select(s => s.PrefabId).Distinct().Single();
            Check(Type(await Street(false, F, true, F, false, withVariants)).EndsWith("local-1-plus-1-tram.v2", StringComparison.Ordinal), "two opposite tracks: the tram variant both ways");
            Check(Type(await Street(false, F, true, null, false, withVariants)).EndsWith("local-1-plus-1-tram-forward.v2", StringComparison.Ordinal), "one track in the street's direction: the forward tram variant");
            Check(Type(await Street(false, F, false, null, false, withVariants)).EndsWith("local-1-plus-1-tram-backward.v2", StringComparison.Ordinal), "one track against the street's direction: the backward tram variant");
        }

        private static ReportEntry Entry(ImportResult r, long way) =>
            r.Report.Layers.Single(l => l.Layer == Layer.Rail).Entries.Single(e => e.Feature.StartsWith("railway osm:way:" + way.ToString(CultureInfo.InvariantCulture) + " ", StringComparison.Ordinal));

        private static RoadType LocalBuilderType() => new RoadType("RoadBuilderPrefab:WorldEngine.local-1-plus-1.v2", 10, 1, 1,
            false, false, true, false, 0, 0, 0, 0, 0, tramTracks: true, isRoadBuilder: true, sidewalks: 2);

        // Davis: the Union Pacific main line (and the station area) runs right across the map.
        private static async Task DavisMainLineIsOneContinuousTrack()
        {
            (ImportResult Result, Railways Osm)? planned = await PlanAsync(TestPlaces.Davis, DetailLevel.MainRoads, Layer.Roads, Layer.Rail);
            if (planned == null) return;
            (ImportResult result, Railways osm) = planned.Value;
            RailPlan rail = result.Plan.Rail ?? throw new Exception("Davis rail was not planned: " + Reasons(result));
            EveryTrackIsReported(TestPlaces.Davis, result, osm);

            var trains = new HashSet<string>(RailTests.FixtureCatalogue().Tracks.Where(t => t.Kind == TrackKind.Train).Select(t => t.PrefabId), StringComparer.Ordinal);
            RoadSubmission[] pieces = rail.Tracks.Submissions.Where(s => trains.Contains(s.PrefabId)).ToArray();
            Check(pieces.Length > 20, "Davis has train track planned (" + pieces.Length + " pieces)");
            // Pieces that meet share an endpoint identity: the widest set of joined pieces is the main line.
            var parent = new Dictionary<string, string>(StringComparer.Ordinal);
            string Find(string x) { while (parent.TryGetValue(x, out string? p) && p != x) x = parent[x] = parent.TryGetValue(p, out string? pp) ? pp : p; return x; }
            foreach (RoadSubmission s in pieces)
            {
                foreach (string id in new[] { s.StartEndpoint, s.EndEndpoint }) if (!parent.ContainsKey(id)) parent[id] = id;
                string a = Find(s.StartEndpoint), b = Find(s.EndEndpoint);
                if (a != b) parent[a] = b;
            }
            double widest = pieces.GroupBy(s => Find(s.StartEndpoint)).Max(g =>
            {
                RoadPoint[] ends = g.SelectMany(s => new[] { s.Start, s.End }).ToArray();
                return Math.Max(ends.Max(p => p.X) - ends.Min(p => p.X), ends.Max(p => p.Z) - ends.Min(p => p.Z));
            });
            Check(widest > 10000, "one continuous train track crosses most of the 14 km map (" + Math.Round(widest) + " m end to end)");
            Check(rail.Tracks.Submissions.All(s => s.TramTracks == RoadTramTracks.None), "track pieces carry no road tram tracks");
        }

        // Street-running tram lines become tram tracks on tram-capable road types.
        private static async Task TramsRunOnTheirStreets(TestPlace place, int minimumPieces)
        {
            (ImportResult Result, Railways Osm)? planned = await PlanAsync(place, DetailLevel.Streets, Layer.Roads, Layer.Rail);
            if (planned == null) return;
            (ImportResult result, Railways osm) = planned.Value;
            RailPlan rail = result.Plan.Rail ?? throw new Exception(place.Name + " rail was not planned: " + Reasons(result));
            RoadsPlan roads = result.Plan.Roads!;
            EveryTrackIsReported(place, result, osm);
            RoadCatalogue catalogue = FixtureCatalogue();
            var tram = new HashSet<string>(catalogue.Types.Where(t => t.TramTracks == true).Select(t => t.PrefabId), StringComparer.Ordinal);
            RoadSubmission[] onStreets = roads.Submissions.Where(s => s.TramTracks != RoadTramTracks.None).ToArray();
            Check(onStreets.Length >= minimumPieces && onStreets.Length == rail.StreetTramPieces, place.Name + " has street-running tram lines on its roads (" + onStreets.Length + " road pieces)");
            Check(onStreets.All(s => tram.Contains(s.PrefabId)), place.Name + ": every road with tram tracks is a road type with tram tracks");
            Check(onStreets.All(s => s.RetryParts.All(p => p.TramTracks == s.TramTracks && p.PrefabId == s.PrefabId)), place.Name + ": the retry parts of a road keep its tram tracks");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Rail);
            if (place == TestPlaces.SanFrancisco)
            {
                foreach (string id in new[] { "160306978", "654563362", "675077531", "675077532" })
                {
                    ReportEntry track = report.Entries.Single(e => e.Feature.StartsWith("railway osm:way:" + id + " ", StringComparison.Ordinal));
                    Check(!track.Reason.Contains("tram tracks on the street", StringComparison.Ordinal),
                        "mapped Muni Metro tunnel " + id + " stays off the surface streets in the plan and report");
                }
            }
            Check(report.Entries.Any(e => e.Feature.EndsWith("(tram)", StringComparison.Ordinal) && e.Outcome != Outcome.Skipped && e.Reason.Contains("tram tracks on the street")),
                place.Name + ": the report names the tram lines put on streets");
            Check(report.Entries.Where(e => e.Feature.StartsWith("Railway ", StringComparison.Ordinal)).All(e => e.Outcome == Outcome.Skipped), place.Name + ": no stations, stops or platforms are built");
            foreach (var g in report.Entries.Where(e => e.Outcome != Outcome.Built && e.Feature.StartsWith("railway ", StringComparison.Ordinal)).GroupBy(e => e.Outcome + ": " + e.Reason.Split(';')[0]).OrderByDescending(g => g.Count()).Take(6))
                Console.WriteLine("    " + g.Count() + " x " + g.Key);

            // Open tram track ends moved onto the end of a street's tram tracks: exactly onto a road piece's end, at most 10 m.
            var roadEnds = new HashSet<(double, double)>(onStreets.SelectMany(s => new[] { (s.Start.X, s.Start.Z), (s.End.X, s.End.Z) }));
            RoadPoint[] snapped = rail.Tracks.Submissions.SelectMany(s => new[] { (Id: s.StartEndpoint, At: s.Start), (Id: s.EndEndpoint, At: s.End) })
                .Where(x => x.Id.StartsWith("rail:street:", StringComparison.Ordinal)).Select(x => x.At).ToArray();
            Check(snapped.All(p => roadEnds.Contains((p.X, p.Z))), place.Name + ": every track end moved onto a street lies exactly on a road piece end with tram tracks");
            double[] moved = report.Entries.SelectMany(e => e.Reason.Split(new[] { "; " }, StringSplitOptions.None))
                .Where(r => r.StartsWith("its end was moved ", StringComparison.Ordinal))
                .Select(r => double.Parse(r.Substring("its end was moved ".Length).Split(' ')[0], CultureInfo.InvariantCulture)).ToArray();
            Check(moved.All(d => d <= RailLayer.StreetEndMetres), place.Name + ": no track end moves more than 10 m");
            Console.WriteLine("    street ends: " + string.Join(" | ", report.Notes) + "; distances " + string.Join(", ", moved.OrderBy(d => d).Select(d => d.ToString("0.0", CultureInfo.InvariantCulture))));
            Console.WriteLine("    " + DirectionCounts(osm, report, roads));

            // Ticket 181: every mapped track continuation shares an endpoint with its neighbour in the plan.
            TrackEnds.Counts ends = TrackEnds.Measure(result, osm, catalogue, place.MapSizeMetres);
            TrackEnds.Print(place.Name, ends);
        }

        // Ticket 179: the mapped tram directions and what the plan made of them.
        internal static string DirectionCounts(Railways osm, LayerReport report, RoadsPlan roads)
        {
            int With(string text) => report.Entries.Count(e => e.Reason.Contains(text, StringComparison.Ordinal));
            RoadSubmission[] tram = roads.Submissions.Where(s => s.TramTracks != RoadTramTracks.None).ToArray();
            return osm.DirectionCoverage() + "; notes: " + With("the game has no two-way single tram track") + " built one-way (no two-way single tram track), "
                + With("a single two-way tram track along the street") + " single two-way along a street, " + With("its direction is not mapped") + " direction not mapped; "
                + "street pieces: " + tram.Count(s => s.TramTracks == RoadTramTracks.Forward) + " forward, " + tram.Count(s => s.TramTracks == RoadTramTracks.Backward) + " backward, "
                + tram.Count(s => s.TramTracks == RoadTramTracks.Both) + " both";
        }

        private static async Task TreesKeepClearOfTracks()
        {
            (ImportResult Result, Railways Osm)? planned = await PlanAsync(TestPlaces.Davis, DetailLevel.MainRoads, Layer.Roads, Layer.Rail, Layer.Trees);
            if (planned == null) return;
            ImportResult result = planned.Value.Result;
            RailPlan rail = result.Plan.Rail!;
            TreesPlan trees = result.Plan.Trees ?? throw new Exception("Davis has no trees plan: " + Reasons(result));
            Dictionary<string, double> widths = FixtureCatalogue().Tracks.ToDictionary(t => t.PrefabId, t => t.WidthMeters);
            var samples = new Dictionary<(int, int), List<(double X, double Z, double R)>>();
            foreach (RoadSubmission s in rail.Tracks.Submissions)
            {
                double r = widths[s.PrefabId] / 2 + WorldEngine.Core.Trees.NetworkCorridors.ClearanceMetres - 0.3;
                for (int i = 0; i <= 200; i++)
                {
                    double t = i / 200d, u = 1 - t;
                    double x = u * u * u * s.Start.X + 3 * u * u * t * s.Control1.X + 3 * u * t * t * s.Control2.X + t * t * t * s.End.X;
                    double z = u * u * u * s.Start.Z + 3 * u * u * t * s.Control1.Z + 3 * u * t * t * s.Control2.Z + t * t * t * s.End.Z;
                    var key = ((int)Math.Floor(x / 32), (int)Math.Floor(z / 32));
                    if (!samples.TryGetValue(key, out var list)) samples[key] = list = new List<(double, double, double)>();
                    list.Add((x, z, r));
                }
            }
            int onTracks = 0;
            for (int i = 0; i < trees.Count; i++)
            {
                double x = trees.X(i), z = trees.Z(i);
                bool hit = false;
                for (int dx = -1; dx <= 1 && !hit; dx++)
                    for (int dz = -1; dz <= 1 && !hit; dz++)
                        if (samples.TryGetValue(((int)Math.Floor(x / 32) + dx, (int)Math.Floor(z / 32) + dz), out var list))
                            hit = list.Any(p => (p.X - x) * (p.X - x) + (p.Z - z) * (p.Z - z) < p.R * p.R);
                if (hit) onTracks++;
            }
            Check(onTracks == 0, "no Davis tree stands on a track: " + onTracks + " do");
        }

        // Every source track with a node on the map is in the report, as built, approximated or skipped.
        private static void EveryTrackIsReported(TestPlace place, ImportResult result, Railways osm)
        {
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Rail);
            var features = new HashSet<string>(report.Entries.Select(e => e.Feature.Split(' ').Skip(1).FirstOrDefault() ?? string.Empty), StringComparer.Ordinal);
            long[] missing = osm.Tracks.Where(w => !features.Contains("osm:way:" + w.Id.ToString(CultureInfo.InvariantCulture))).Select(w => w.Id).ToArray();
            Check(missing.Length == 0, place.Name + ": every source track on the map is in the report; missing " + missing.Length + ": " + string.Join(", ", missing.Take(10)));
            RailPlan rail = result.Plan.Rail!;
            int Count(Outcome o) => report.Entries.Where(e => e.Outcome == o).Sum(e => Math.Max(1, e.Count));
            string prefabs = string.Join(", ", rail.Tracks.Submissions.GroupBy(s => s.PrefabId).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key + " x" + g.Count()));
            int underground = report.Entries.Count(e => e.Reason.StartsWith("subway", StringComparison.Ordinal) || e.Reason.StartsWith("runs underground", StringComparison.Ordinal));
            Console.WriteLine("  " + place.Name + " rail: " + osm.Tracks.Count + " source tracks on the map; report " + Count(Outcome.Built) + " built, " + Count(Outcome.Approximated)
                + " approximated, " + Count(Outcome.Skipped) + " skipped (" + underground + " underground or subway); " + rail.Tracks.Submissions.Count + " track pieces ("
                + prefabs + "); " + rail.StreetTramPieces + " road pieces with tram tracks");
            Check(osm.Tracks.Where(w => w.Value == "subway").All(w => report.Entries.Any(e => e.Feature.StartsWith("railway osm:way:" + w.Id.ToString(CultureInfo.InvariantCulture) + " ", StringComparison.Ordinal) && e.Outcome == Outcome.Skipped)),
                place.Name + ": subway is skipped");
        }

        private static async Task<(ImportResult, Railways)?> PlanAsync(TestPlace place, DetailLevel detail, params Layer[] layers)
        {
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null) return null;
            Railways? osm = await Railways.ReadAsync(place, source);
            if (osm == null) { PlaceSuites.Skip(TestPlaces.SuiteName(place), place, "transport recording"); return null; }
            var request = new ImportRequest(place.Latitude, place.Longitude, layers, place.MapSizeMetres)
            {
                RoadCatalogue = FixtureCatalogue(),
                DetailLevel = detail,
                RoadRetryPause = TimeSpan.Zero
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            return (result, osm);
        }

        private static string Reasons(ImportResult result) =>
            string.Join("; ", result.Report.Layers.SelectMany(l => l.Entries).Where(e => e.Outcome == Outcome.Skipped).Take(5).Select(e => e.Feature + ": " + e.Reason));

        // The road fixture (a real 1.6.4f1 export) with the track types and tram-capable roads of
        // Fixtures/rail-additions.txt, which is provisional (see that file).
        internal static RoadCatalogue FixtureCatalogue()
        {
            string roads = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "road-catalogue.txt"));
            string[] additions = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "rail-additions.txt"));
            var tram = new HashSet<string>(additions.Where(l => l.StartsWith("tramroad\t", StringComparison.Ordinal)).Select(l => l.Substring("tramroad\t".Length).Trim()), StringComparer.Ordinal);
            IEnumerable<string> lines = roads.Split('\n').Select(l => l.TrimEnd('\r')).Select(l =>
            {
                if (!l.StartsWith("road\t", StringComparison.Ordinal)) return l;
                string prefab = l.Split('\t').First(f => f.StartsWith("prefab=", StringComparison.Ordinal)).Substring(7);
                return l + "\ttramTracks=" + (tram.Contains(prefab) ? "1" : "0");
            });
            return RoadCatalogue.Parse(string.Join("\n", lines) + "\n" + string.Join("\n", additions.Where(l => l.StartsWith("track\t", StringComparison.Ordinal))) + "\n");
        }

        private static void Fails(Action action, string expected, string what)
        {
            try { action(); }
            catch (RoadCatalogueFormatException ex)
            {
                Check(ex.Message.IndexOf(expected, StringComparison.Ordinal) >= 0, what + " gives a clear error (" + ex.Message + ")");
                return;
            }
            throw new Exception("Check failed: " + what + " was accepted");
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
            _checks++;
        }
    }
}
