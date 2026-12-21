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
    /// Ticket #93: the offline model of the game's invalid-shape test (<see cref="GameShape"/>) and
    /// the planner's repair of the commonest refusal it finds, a ground road end folding at a sharp
    /// junction close to the next one (<see cref="ShapeRepair"/>).
    /// </summary>
    internal static class ShapeRepairTests
    {
        private static readonly GameShape.Net Road16 = GameShape.Net.Road("R", 16, false);

        public static int Run()
        {
            int checks = 0;
            checks += OrdinaryJunctionsDoNotFold();
            checks += ASharpJunctionBeforeTheNextFolds();
            checks += TurningTheEndClearsTheFold();
            checks += PiecesThatMayNotMoveKeepTheirCourse();
            checks += TheCatalogueCarriesNodeOffsets();
            checks += AGradeChangeCanFoldAnOtherwiseClearFork();
            checks += PreviewCutsStayInTheOriginalSubmission();
            checks += RepairsGroundForkWithoutMovingItsJunctions();
            checks += ShallowFreewayExitKeepsTheThroughLanes();
            checks += NarrowsGroundForkWhenEasingDoesNotFit();
            Console.WriteLine("Shape repair tests: PASS (" + checks + " checks)");
            return checks;
        }

        // Straight on, a T, a crossing and a 30 degree fork with long arms: the outlines part well
        // within the pieces, as the game builds them every day.
        private static int OrdinaryJunctionsDoNotFold()
        {
            Check(Folds(S("a", "n0", "n1", 0, 0, 100, 0), S("b", "n1", "n2", 100, 0, 200, 0)) == 0, "straight on");
            Check(Folds(S("a", "n0", "n1", 0, 0, 100, 0), S("b", "n1", "n2", 100, 0, 200, 0), S("c", "n1", "n3", 100, 0, 100, 100)) == 0, "a T");
            Check(Folds(S("a", "n0", "n1", 0, 0, 100, 0), S("b", "n1", "n2", 100, 0, 200, 0), S("c", "n1", "n3", 100, 0, 100, 100), S("d", "n4", "n1", 100, -100, 100, 0)) == 0, "a crossing");
            Check(Folds(Fork(30, 100)) == 0, "a 30 degree fork with 100 m arms");
            return 4;
        }

        // A 20 degree fork of 16 m roads whose arms reach the next junctions after 50 m: the two arms
        // overlap for about 47 m, and the next junction needs its own cut-back too.
        private static int ASharpJunctionBeforeTheNextFolds()
        {
            IReadOnlyList<GameShape.Fold> folds = GameShape.Predict(Fork(20, 50), s => Road16);
            Check(folds.Any(f => f.Node == "n1"), "a 20 degree fork with 50 m arms folds at the fork: " + string.Join(", ", folds));
            return 1;
        }

        private static int PreviewCutsStayInTheOriginalSubmission()
        {
            RoadSubmission[] roads = Fork(20, 120);
            RoadSubmission arm = roads[2];
            var near = RoadsFinish.Segment(arm, 0, 0.25, arm.StartEndpoint, "game-cut");
            var far = RoadsFinish.Segment(arm, 0.25, 1, "game-cut", arm.EndEndpoint);
            var placement = new CourseConnections.Result(roads.Where(p => p != arm).Concat(new[] { near, far }).ToArray());
            placement.SourceOf.Add(near, arm);
            placement.SourceOf.Add(far, arm);
            Check(ShapeVsGame.PreviewGround(roads, _ => Road16, null).Count == 0, "the uncut preview clears the fork");
            var preview = ShapeVsGame.PreviewGround(roads, _ => Road16, null, placement: placement);
            Check(preview.SetEquals(new[] { arm }), "a fold on a cut's nearer piece defers its entire original submission");
            return 2;
        }

        private static int AGradeChangeCanFoldAnOtherwiseClearFork()
        {
            RoadSubmission[] pieces = Fork(20, 54);
            GameShape.Net road = GameShape.Net.Road("R", 16, false, 0.5);
            double H(double x, double z) => 0.2 * (Math.Abs(x - 100) + Math.Abs(z));
            Check(GameShape.Predict(pieces, s => road).Count == 0, "the flat fork has room for both outlines");
            Check(GameShape.Predict(pieces, s => road, null, H).Any(f => f.Piece == pieces[2] && f.Node == "n1"),
                "the same fork folds at the junction when grades are included");
            var preview = ShapeVsGame.PreviewGround(new[] { pieces[0], pieces[2], pieces[1], pieces[3], pieces[4] }, s => road, H);
            Check(preview.SetEquals(new[] { pieces[1] }), "the later arm is flagged for the fold it creates on the already built arm");
            return 3;
        }

        private static int TurningTheEndClearsTheFold()
        {
            RoadSubmission[] pieces = Fork(20, 50);
            int before = Folds(pieces);
            var notes = new Dictionary<string, string>();
            IReadOnlyList<RoadSubmission> repaired = ShapeRepair.Run(pieces, s => Road16, s => true, notes);
            int after = GameShape.Predict(repaired, s => Road16).Count;
            Check(before > 0 && after == 0, "no fold left after the repair: " + before + " -> " + after);
            Check(repaired.Count == pieces.Length, "no piece added or removed");
            for (int i = 0; i < pieces.Length; i++)
            {
                RoadSubmission a = pieces[i], b = repaired[i];
                Check(a.StartEndpoint == b.StartEndpoint && a.EndEndpoint == b.EndEndpoint && Same(a.Start, b.Start) && Same(a.End, b.End),
                    a.PieceId + " keeps its junctions and end positions");
            }
            Check(notes.Count > 0 && notes.Values.All(n => n.Contains("turned")), "every turned road is noted: " + string.Join("; ", notes.Values));
            return 4;
        }

        private static int ShallowFreewayExitKeepsTheThroughLanes()
        {
            // The I-710 merge at the north edge of Long Beach. The through lanes stay fixed.
            var roads = new[] {
                FoldRepairTests.S("in", "in", "through", "a", "j", -1731, 6955, -1731, 7089),
                FoldRepairTests.S("out", "out", "combined", "j", "b", -1731, 7089, -1731, 7140),
                FoldRepairTests.S("ramp", "ramp", "link", "c", "j", -1715, 6940, -1731, 7089)
            };
            GameShape.Net Net(RoadSubmission p) => GameShape.Net.Road(p.PrefabId, p.PrefabId == "link" ? 12 : p.PrefabId == "through" ? 16 : 24, true, 0.5);
            var notes = new Dictionary<string, string>();
            var repaired = GroundJunctionRepair.Run(roads, Net, p => p == roads[2], _ => 12,
                _ => Array.Empty<string>(), null, null, notes, p => p == roads[2] ? 1 : 0, p => new[] { p.Start, p.End });
            Check(GameShape.Predict(roads, Net).Count > 0 && GameShape.Predict(repaired, Net).Count == 0, "the shallow motorway merge clears");
            Check(repaired[0] == roads[0] && repaired[1] == roads[1] && Same(repaired[2].Start, roads[2].Start)
                && Same(repaired[2].End, roads[2].End) && Same(repaired[2].Control1, roads[2].Control1), "only the ramp's near tangent changes");
            var restricted = GroundJunctionRepair.Run(roads, Net, p => p == roads[2], _ => 12,
                _ => Array.Empty<string>(), null, null, new Dictionary<string, string>(), _ => -1, p => new[] { p.Start, p.End });
            Check(restricted[2] == roads[2] && notes.ContainsKey(roads[2].Feature), "a protected merge gets no ramp turn and an eased one is reported");
            return 3;
        }

        private static int RepairsGroundForkWithoutMovingItsJunctions()
        {
            RoadSubmission[] roads = Fork(16, 65);
            var notes = new Dictionary<string, string>();
            var repaired = GroundJunctionRepair.Run(roads, _ => Road16, _ => true, _ => 16,
                _ => Array.Empty<string>(), null, null, notes);
            Check(Folds(repaired.ToArray()) < Folds(roads), "the ground repair clears the short fork");
            Check(repaired.Count == roads.Length && repaired.Zip(roads).All(pair =>
                pair.First.PieceId == pair.Second.PieceId && pair.First.SourceId == pair.Second.SourceId
                && pair.First.StartEndpoint == pair.Second.StartEndpoint && pair.First.EndEndpoint == pair.Second.EndEndpoint
                && Same(pair.First.Start, pair.Second.Start) && Same(pair.First.End, pair.Second.End)),
                "every source road keeps its ordered junctions and geometry endpoints");
            Check(repaired.Zip(roads).Where(pair => !ReferenceEquals(pair.First, pair.Second)).All(pair =>
                notes.TryGetValue(pair.First.Feature, out string? note) && note.Contains(GroundJunctionRepair.Note) && note.Contains("degrees")),
                "every eased handle is reported with its angle");
            Check(repaired.Zip(roads).All(pair => Enumerable.Range(0, 17).All(i =>
            {
                RoadPoint a = RoadsFinish.PointAt(pair.First, i / 16d), b = RoadsFinish.PointAt(pair.Second, i / 16d);
                return Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z)) <= 2.000001;
            })), "no ground course moves more than two metres");
            return 4;
        }

        private static int NarrowsGroundForkWhenEasingDoesNotFit()
        {
            RoadSubmission[] roads = Fork(20, 50);
            GameShape.Net road8 = GameShape.Net.Road("N", 8, false);
            GameShape.Net Net(RoadSubmission p) => p.PrefabId == "N" ? road8 : Road16;
            var notes = new Dictionary<string, string>();
            var repaired = GroundJunctionRepair.Run(roads, Net, p => p.PieceId == "c", p => Net(p).Width,
                _ => new[] { "N" }, null, null, notes);
            Check(GameShape.Predict(repaired, Net).Count < Folds(roads), "a narrower arm clears the fold");
            Check(repaired[2].PrefabId == "N" && repaired.Where((p, i) => i != 2).SequenceEqual(roads.Where((p, i) => i != 2)),
                "only the allowed arm changes");
            Check(notes.Count == 1 && notes[roads[2].Feature].Contains("8 m wide") && notes[roads[2].Feature].Contains("16 m wide"),
                "the approximation gives both widths");
            return 3;
        }

        private static int PiecesThatMayNotMoveKeepTheirCourse()
        {
            RoadSubmission[] pieces = Fork(20, 50);
            var notes = new Dictionary<string, string>();
            IReadOnlyList<RoadSubmission> repaired = ShapeRepair.Run(pieces, s => Road16, s => false, notes);
            Check(repaired.Zip(pieces, (a, b) => ReferenceEquals(a, b)).All(x => x) && notes.Count == 0, "nothing turns when no piece may move");
            // Arms ending 10 m apart overlap all the way: no turn helps, so the fork stays as mapped.
            RoadSubmission[] tight = Fork(20, 30);
            repaired = ShapeRepair.Run(tight, s => Road16, s => true, notes);
            Check(repaired.Zip(tight, (a, b) => ReferenceEquals(a, b)).All(x => x) && notes.Count == 0, "a turn that does not help is not kept");
            return 2;
        }

        // A catalogue export with the composition node offset (ticket #93) hands it to the model; an
        // older export without it parses as before, and writes back without it.
        private static int TheCatalogueCarriesNodeOffsets()
        {
            const string header = "format\tworldengine-road-catalogue/1\ngame\t1.6.4f1\n";
            const string road = "road\tprefab=RoadPrefab:Test\twidth=16\tforward=1\tbackward=1\toneway=0\thighway=0\tground=1\tupgrade=0\tbus=0\ttram=0\tbike=0\tparking=0\tminEdge=0";
            RoadCatalogue with = RoadCatalogue.Parse(header + road + "\tnodeOffset=1.5\n");
            RoadCatalogue without = RoadCatalogue.Parse(header + road + "\n");
            Check(with.Types[0].NodeOffsetMeters == 1.5 && without.Types[0].NodeOffsetMeters == null, "node offset parsed when present, unknown when not");
            Check(RoadCatalogue.Parse(with.ToText()).Types[0].NodeOffsetMeters == 1.5 && !without.ToText().Contains("nodeOffset"), "node offset written back only when known");
            RoadSubmission s = new RoadSubmission("f", "a", "a", "RoadPrefab:Test", "n0", "n1", new RoadPoint(0, 0), new RoadPoint(3, 0), new RoadPoint(6, 0), new RoadPoint(10, 0));
            Check(GameShape.Nets(with)(s).NodeOffset == 1.5 && GameShape.Nets(without, 0.5)(s).NodeOffset == 0.5, "the model uses the catalogue's node offset, or the stand-in");
            return 3;
        }

        /// <summary>
        /// The recorded places: the planner's turned ends cut the model's expected invalid shapes of
        /// the ground road pass, and every turned piece keeps its junctions.
        /// </summary>
        public static async Task<int> Places()
        {
            int checks = 0;
            foreach (TestPlace place in new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Monaco, TestPlaces.Amsterdam })
                checks += await Place(place);
            return checks;
        }

        private static async Task<int> Place(TestPlace place)
        {
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            Func<RoadSubmission, GameShape.Net> nets = GameShape.Nets(catalogue);
            async Task<(IReadOnlyList<RoadSubmission> Pieces, ImportReport Report)> Plan(bool turn)
            {
                ImportResult result = await ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, place.MapSizeMetres)
                {
                    RoadCatalogue = catalogue, RoadRetryPause = TimeSpan.Zero, DetailLevel = DetailLevel.Everything, TurnSharpEnds = turn, CommonStems = false, RepairFolds = false
                }, recorded, null, CancellationToken.None);
                return (result.Plan.Roads?.Submissions ?? throw new Exception(place.Name + ": no roads planned"), result.Report);
            }
            // The two plans are compared junction by junction to show that turning sharp ends changes none. The later step that
            // joins a dead end stopping just short of another road's end (RoadSpread) decides by distance, so it can join one in
            // one geometry and not in the other; it is switched off for this comparison and has its own tests.
            double snap = RoadSpread.SnapMetres;
            RoadSpread.SnapMetres = 0;
            IReadOnlyList<RoadSubmission> mapped, turned;
            ImportReport mappedReport, turnedReport;
            try
            {
                (mapped, mappedReport) = await Plan(false);
                (turned, turnedReport) = await Plan(true);
            }
            finally { RoadSpread.SnapMetres = snap; }
            int before = GameShape.Predict(mapped, nets).Count, after = GameShape.Predict(turned, nets).Count;
            Console.WriteLine(place.Name + ": expected invalid shapes of the road pass " + before + " -> " + after);
            Check(after < before, place.Name + ": fewer expected invalid shapes: " + before + " -> " + after);
            LayerReport a = mappedReport.Layers.Single(l => l.Layer == Layer.Roads), b = turnedReport.Layers.Single(l => l.Layer == Layer.Roads);
            // A stub can pass the later short-dead-end checks on only one of the two finished geometries.
            bool OnlyRestoredStubsDiffer(IReadOnlyList<RoadSubmission> pieces, IReadOnlyList<RoadSubmission> other, LayerReport report)
            {
                var otherIds = new HashSet<string>(other.Select(s => s.PieceId), StringComparer.Ordinal);
                var restored = report.Entries.Where(e => e.Outcome == Outcome.Approximated
                    && (e.Reason.Contains("dead end was built as ") || e.Reason.Contains("its dead end was lengthened by ")))
                    .ToDictionary(e => e.Feature, StringComparer.Ordinal);
                return pieces.Where(s => !otherIds.Contains(s.PieceId)).All(s => restored.ContainsKey(s.Feature));
            }
            Check(OnlyRestoredStubsDiffer(mapped, turned, a) && OnlyRestoredStubsDiffer(turned, mapped, b),
                place.Name + ": only stubs restored after shape repair may change the number of pieces: " + mapped.Count + " -> " + turned.Count);
            var mappedIds = new HashSet<string>(mapped.Select(s => s.PieceId), StringComparer.Ordinal);
            var ends = new HashSet<(string Piece, string Start, string End)>(mapped.Select(s => (s.PieceId, s.StartEndpoint, s.EndEndpoint)));
            Check(turned.Where(s => mappedIds.Contains(s.PieceId)).All(s => ends.Contains((s.PieceId, s.StartEndpoint, s.EndEndpoint))),
                place.Name + ": every piece present in both plans keeps its junctions");
            Check(a.Entries.Sum(e => e.Count) == b.Entries.Sum(e => e.Count), place.Name + ": every source road is still accounted for");
            Check(b.Entries.Count(e => e.Reason.Contains("turned")) > 0, place.Name + ": turned roads are reported as approximated");
            return 5;
        }

        private static RoadSubmission[] Fork(double degrees, double armMetres)
        {
            double r = degrees * Math.PI / 180;
            double cx = 100 + armMetres * Math.Cos(r), cz = armMetres * Math.Sin(r);
            return new[]
            {
                S("a", "n0", "n1", 0, 0, 100, 0),
                S("b", "n1", "n2", 100, 0, 100 + armMetres, 0),
                S("c", "n1", "n3", 100, 0, cx, cz),
                S("d", "n2", "n4", 100 + armMetres, 0, 100 + armMetres, -60),
                S("e", "n3", "n5", cx, cz, cx, cz + 60),
            };
        }

        private static int Folds(params RoadSubmission[] pieces) => GameShape.Predict(pieces, s => Road16).Count;

        private static RoadSubmission S(string id, string a, string b, double ax, double az, double bx, double bz) =>
            new RoadSubmission("f:" + id, id, id, "R", a, b, new RoadPoint(ax, az), new RoadPoint(ax + (bx - ax) / 3, az + (bz - az) / 3),
                new RoadPoint(ax + 2 * (bx - ax) / 3, az + 2 * (bz - az) / 3), new RoadPoint(bx, bz));

        private static bool Same(RoadPoint a, RoadPoint b) => a.X == b.X && a.Z == b.Z;

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
