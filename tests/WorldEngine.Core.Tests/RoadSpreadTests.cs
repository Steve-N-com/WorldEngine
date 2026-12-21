using System;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// <see cref="RoadSpread"/>: roads lying on each other with no junction between are parted (the two
    /// carriageways of a motorway mapped closer together than the game's highway is wide), and a dead
    /// end that stops just short of another road's end is joined to it.
    /// </summary>
    internal static class RoadSpreadTests
    {
        private static readonly RoadCatalogue Catalogue = new RoadCatalogue("test", new[]
        {
            new RoadType("wide", 20, 4, 0, true, true, true, false, null, null, null, null, 0),
            new RoadType("street", 10, 1, 1, false, false, true, false, null, null, null, null, 0),
        });

        public static int Run()
        {
            int checks = 0;
            Check(!RoadSpread.WithinBudget(0, 5.1, 0, 8) && RoadSpread.WithinBudget(0, 2, 0, 8),
                "spreading counts earlier moves toward the ten metre limit");
            Check(!RoadSpread.WithinBudget(12, 0, 1, 0) && RoadSpread.WithinBudget(12, 0, -1, 0),
                "spreading may shorten a long merge but never extend it");
            checks += 2;
            checks += RepairBetweenFixedEnds();
            checks += SurfaceArmsAtAPortal();
            checks += ACloseForkBetweenSamples();
            checks += CarriagewaysOnEachOtherArePartedTogetherWithTheirNeighbours();
            checks += RoadsAtDifferentHeightsAndFarApartStay();
            checks += AnEndOnTheMapsEdgeStays();
            checks += ARoadThatCrossesAnotherMayMoveWhileItKeepsItsHeightAboveIt();
            checks += NoNewGroundCrossings();
            checks += ADeadEndJustShortOfAnotherEndIsJoined();
            checks += ADeadEndFarFromAnyEndStays();
            Console.WriteLine("Road spread tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static int ACloseForkBetweenSamples()
        {
            var straight = S("main", "street", "fork", "a", 0, 0, 100, 0);
            var arm = S("branch", "street", "fork", "b", 0, 0, 100, 20);
            arm.Control1 = new RoadPoint(33, -1);
            arm.Control2 = new RoadPoint(67, 10);
            var grid = new GroundCrossings.Grid();
            var fine = new GroundCrossings.Grid(64);
            grid.Add(straight);
            grid.Add(arm);
            fine.Add(straight);
            Check(!grid.Hits(arm).Any() && fine.Hits(arm).Any(), "the fork crosses again before the first coarse sample");
            GroundCrossingRepair.Apply(new RoadsPlan(new[] { straight, arm }), Catalogue.Types.ToDictionary(t => t.PrefabId), grid,
                p => p == arm ? new[] { p.Start, p.End } : Array.Empty<RoadPoint>(), null, null, null);
            Check(!grid.Hits(arm).Any() && !fine.Hits(arm).Any() && arm.StartEndpoint == straight.StartEndpoint,
                "the fork clears the street between samples without losing its junction");
            return 2;
        }

        private static int SurfaceArmsAtAPortal()
        {
            // Two surface arms cross again six metres from their shared node.
            var incoming = S("in", "street", "a", "junction", -10.36, -36.45, 0, 0);
            incoming.Control1 = new RoadPoint(-5.1, -24.26);
            incoming.Control2 = new RoadPoint(-8.21, -10.83);
            var outgoing = S("out", "street", "junction", "b", 0, 0, -11.79, -17.63);
            outgoing.Control1 = new RoadPoint(-4.69, -12.23);
            outgoing.Control2 = new RoadPoint(-7.79, -4.23);
            var ramp = S("ramp", "street", "junction", "c", 0, 0, 60, 0);
            ramp.Level = -1;
            var roads = new[] { incoming, outgoing, ramp };
            var grid = new GroundCrossings.Grid();
            foreach (var road in roads) grid.Add(road);
            Check(grid.Hits(incoming).Any(), "the two surface arms cross before the portal");
            GroundCrossingRepair.Apply(new RoadsPlan(roads), Catalogue.Types.ToDictionary(t => t.PrefabId), grid,
                p => new[] { p.Start, p.End }, null, null, null);
            Check(!grid.Hits(incoming).Any() && incoming.EndEndpoint == outgoing.StartEndpoint
                && ramp.Control1.X == 20 && ramp.Control1.Z == 0 && ramp.Level == -1, "the arms separate without changing the ramp");
            return 2;
        }

        private static int RepairBetweenFixedEnds()
        {
            var bend = S("bend", "street", "a", "b", 0, 0, 100, 0);
            bend.Control1 = new RoadPoint(33, 10);
            bend.Control2 = new RoadPoint(67, 10);
            var north = S("north", "street", "c", "d", 50, 5, 50, 80);
            var south = S("south", "street", "e", "f", 50, -14, 50, -80);
            var pieces = new[] { bend, north, south };
            var grid = new GroundCrossings.Grid();
            foreach (var p in pieces) grid.Add(p);
            var report = new System.Collections.Generic.List<ReportEntry> { new ReportEntry(Outcome.Built, bend.Feature, "") };
            var types = Catalogue.Types.ToDictionary(t => t.PrefabId);
            var plan = new RoadsPlan(pieces);
            Check(grid.Hits(bend).Any(h => h.Other == north), "the fitted curve crosses the north arm");
            GroundCrossingRepair.Apply(plan, types, grid, _ => Array.Empty<RoadPoint>(), null, null, report);
            Check(bend.Control1.Z == 10 && report[0].Outcome == Outcome.Built, "without the mapped course the bend stays put");
            GroundCrossingRepair.Apply(plan, types, grid, p => p == bend ? new[] { bend.Start, bend.End } : Array.Empty<RoadPoint>(), null, null, report);
            var fine = new GroundCrossings.Grid(32);
            foreach (var p in pieces) fine.Add(p);
            Check(pieces.All(p => !grid.Hits(p).Any() && !fine.Hits(p).Any()), "the bend clears both arms at both sample densities");
            Check(bend.Start.X == 0 && bend.End.X == 100 && bend.Start.Z == 0 && bend.End.Z == 0
                && bend.StartEndpoint == "a" && bend.EndEndpoint == "b", "junction positions and identities stay fixed");
            Check(report.Single().Outcome == Outcome.Approximated && report[0].Reason.Contains("adjusted a curve"), "report the refit");

            var through = S("through", "street", "g", "h", 50, -80, 50, 80);
            var straight = S("straight", "street", "i", "j", 0, 0, 100, 0);
            var blocked = new RoadsPlan(new[] { straight, through });
            grid = new GroundCrossings.Grid();
            foreach (var p in blocked.Submissions) grid.Add(p);
            GroundCrossingRepair.Apply(blocked, types, grid, p => new[] { p.Start, p.End }, null, null, report);
            Check(straight.Control1.Z == 0 && through.Control1.X == 50 && GroundCrossings.Report(blocked.Submissions, report) == 1,
                "a real crossing without a mapped node stays visible, without an invented connection");
            return 6;
        }

        private static int CarriagewaysOnEachOtherArePartedTogetherWithTheirNeighbours()
        {
            // Two 20 m carriageways 12 m apart, each of three pieces in a line; a side street joins the middle of one.
            RoadSubmission[] north = Line("n", "wide", 0, 6, 3), south = Line("s", "wide", 0, -6, 3);
            RoadSubmission side = S("side", "street", "n:1", "side:end", 100, 6, 100, 106);
            var plan = new RoadsPlan(north.Concat(south).Append(side));
            RoadSpread.Result result = RoadSpread.Apply(plan, Catalogue);
            Check(result.LyingBefore > 0, "the carriageways are found lying on each other: " + result.LyingBefore);
            double gap = north[1].Start.Z - south[1].Start.Z;
            Check(gap >= 19.5, "the middle pieces are parted to the two half widths: " + gap);
            Check(Moved(north[1], 6) <= RoadSpread.CapMetres + 1e-9 && Moved(south[1], -6) <= RoadSpread.CapMetres + 1e-9, "no end moved further than the cap");
            Check(north[0].End.X == north[1].Start.X && north[0].End.Z == north[1].Start.Z, "pieces of one road still meet at one position");
            Check(side.Start.X == north[1].Start.X && side.Start.Z == north[1].Start.Z, "the side street moved with the junction it joins");
            Check(north[1].Control1.Z == north[1].Start.Z, "a handle moves with its end (the piece stays straight)");
            Check(result.Note().Contains("moved aside"), "the report says roads were moved: " + result.Note());
            // On ground that is not level the roads are parted just the same (the height between two roads side by side is only the ground's slope).
            RoadSubmission[] up = Line("un", "wide", 0, 6, 3), down = Line("us", "wide", 0, -6, 3);
            RoadSpread.Result sloping = RoadSpread.Apply(new RoadsPlan(up.Concat(down)), Catalogue, (x, z) => 100 + z * 0.05 + x * 0.02);
            Check(sloping.EndsMoved > 0 && !sloping.GaveUp && up[1].Start.Z - down[1].Start.Z >= 19.5, "roads on a slope are parted too: " + (up[1].Start.Z - down[1].Start.Z));
            return 8;
        }

        private static int RoadsAtDifferentHeightsAndFarApartStay()
        {
            RoadSubmission[] ground = Line("g", "wide", 0, 0, 3), bridge = Line("b", "wide", 0, 4, 3), far = Line("f", "wide", 0, 60, 3);
            foreach (RoadSubmission s in bridge) { s.Level = 1; s.StartElevationMetres = 9; s.EndElevationMetres = 9; }
            RoadSpread.Result result = RoadSpread.Apply(new RoadsPlan(ground.Concat(bridge).Concat(far)), Catalogue);
            Check(result.LyingBefore == 0 && result.EndsMoved == 0, "a bridge 9 m above a road and a road 60 m away are left alone: " + result.LyingBefore);
            Check(ground[1].Start.Z == 0 && bridge[1].Start.Z == 4 && far[1].Start.Z == 60, "nothing moved");
            Check(result.Note().Length == 0, "nothing to report");
            return 3;
        }

        private static int AnEndOnTheMapsEdgeStays()
        {
            RoadSubmission a = S("a", "wide", "map-edge:1:0", "a:1", 0, 6, 100, 6), b = S("b", "wide", "map-edge:1:1", "b:1", 0, -6, 100, -6);
            RoadSpread.Apply(new RoadsPlan(new[] { a, b }), Catalogue);
            Check(a.Start.Z == 6 && b.Start.Z == -6, "the ends on the map's edge stay where they are");
            Check(a.End.Z > 6 && b.End.Z < -6, "the other ends are parted");
            return 2;
        }

        private static int ARoadThatCrossesAnotherMayMoveWhileItKeepsItsHeightAboveIt()
        {
            // Two level decks 9 m up, 12 m apart, both passing over a street: moved apart they are as high above it as before.
            RoadSubmission a = S("a", "wide", "a:0", "a:1", 0, 6, 100, 6), b = S("b", "wide", "b:0", "b:1", 0, -6, 100, -6);
            RoadSubmission under = S("under", "street", "u:0", "u:1", 50, -80, 50, 80);
            foreach (RoadSubmission deck in new[] { a, b })
            {
                deck.Level = 1; deck.StartElevationMetres = 9; deck.EndElevationMetres = 9; deck.StartHeightMetres = 9; deck.EndHeightMetres = 9;
                deck.Crossings = new[] { new RoadCrossing("under", "road under", 50, deck.Start.Z, 9, 0) };
            }
            RoadSpread.Result level = RoadSpread.Apply(new RoadsPlan(new[] { a, b, under }), Catalogue);
            Check(level.EndsMoved > 0 && a.Start.Z > 6 && b.Start.Z < -6, "decks that stay as high above the street are parted: " + a.Start.Z + " / " + b.Start.Z);

            // The same, but the street climbs across the decks' line (0 m at the south end, 8 m at the north): a deck moved
            // north would stand lower above it, so that deck stays and the other makes the room.
            RoadSubmission c = S("c", "wide", "c:0", "c:1", 0, 6, 100, 6), d = S("d", "wide", "d:0", "d:1", 0, -6, 100, -6);
            RoadSubmission ramp = S("ramp", "street", "r:0", "r:1", 50, -80, 50, 80);
            ramp.Level = 1; ramp.StartHeightMetres = 0; ramp.EndHeightMetres = 8; ramp.EndElevationMetres = 8;
            foreach (RoadSubmission deck in new[] { c, d })
            {
                deck.Level = 2; deck.StartElevationMetres = 13; deck.EndElevationMetres = 13; deck.StartHeightMetres = 13; deck.EndHeightMetres = 13;
            }
            RoadSpread.Apply(new RoadsPlan(new[] { c, d, ramp }), Catalogue);
            Check(c.Start.Z == 6 && c.End.Z == 6, "a deck that would come closer to the road under it stays: " + c.Start.Z);
            Check(d.Start.Z < -6, "the other deck moves away: " + d.Start.Z);
            return 3;
        }

        private static int NoNewGroundCrossings()
        {
            // The top carriageway already overlaps the tip of a side street. Pushing it
            // north would cut through the tip even though no new outlines would touch.
            var a = S("a", "wide", "a0", "a1", 0, 6, 100, 6);
            var b = S("b", "wide", "b0", "b1", 0, -6, 100, -6);
            var tip = S("tip", "street", "t0", "t1", 50, 9, 50, 80);
            var result = RoadSpread.Apply(new RoadsPlan(new[] { a, b, tip }), Catalogue);
            Check(a.Start.Z == 6 && a.End.Z == 6 && b.End.Z < -6 && !result.GaveUp,
                "only the move that crosses a street is taken back");

            // A tempting snap beyond an unrelated crossing road must leave the end alone.
            var left = S("left", "street", "l0", "l1", 0, 0, 100, 0);
            var right = S("right", "street", "r0", "r1", 105, 0, 200, 0);
            var across = S("across", "street", "c0", "c1", 103, -50, 103, 50);
            result = RoadSpread.Apply(new RoadsPlan(new[] { left, right, across }), Catalogue);
            Check(result.DeadEndsJoined == 0 && left.End.X == 100 && right.Start.X == 105,
                "joining dead ends cannot cross another road");
            var past = S("past", "street", "p0", "p1", 100, 3, 200, 3);
            var spur = S("spur", "street", "s0", "s1", 0, 0, 100, 0);
            // The approaching road would share both ends with a curved piece and cross it again.
            var curved = S("curved", "street", "s0", "p0", 0, 0, 100, 3);
            curved.Control1 = new RoadPoint(33, 5);
            curved.Control2 = new RoadPoint(66, 1);
            result = RoadSpread.Apply(new RoadsPlan(new[] { spur, curved, past }), Catalogue);
            Check(spur.EndEndpoint == "s1", "a shared end cannot hide a second crossing beside the junction");
            return 3;
        }

        private static int ADeadEndJustShortOfAnotherEndIsJoined()
        {
            // Two streets in one line with a 3 m gap between their ends; a third road leaves the far side.
            RoadSubmission left = S("left", "street", "l:0", "l:1", 0, 0, 100, 0), right = S("right", "street", "r:0", "r:1", 103, 0, 200, 0);
            RoadSubmission on = S("on", "street", "r:1", "o:1", 200, 0, 200, 100);
            RoadSpread.Result result = RoadSpread.Apply(new RoadsPlan(new[] { left, right, on }), Catalogue);
            Check(result.DeadEndsJoined == 1, "one dead end is joined: " + result.DeadEndsJoined);
            Check(left.EndEndpoint == right.StartEndpoint, "the two ends are one junction now");
            Check(left.End.X == right.Start.X && left.End.Z == right.Start.Z, "at one position");
            Check(result.Note().Contains("joined"), "and the report says so: " + result.Note());
            return 4;
        }

        private static int ADeadEndFarFromAnyEndStays()
        {
            RoadSubmission left = S("left", "street", "l:0", "l:1", 0, 0, 100, 0), right = S("right", "street", "r:0", "r:1", 130, 0, 200, 0);
            RoadSubmission across = S("across", "street", "c:0", "c:1", 104, -50, 104, -9);
            RoadSpread.Result result = RoadSpread.Apply(new RoadsPlan(new[] { left, right, across }), Catalogue);
            Check(result.DeadEndsJoined == 0, "a dead end 30 m from the next end, and one at a right angle 9.8 m away, stay dead ends: " + result.DeadEndsJoined);
            Check(left.EndEndpoint == "l:1" && left.End.X == 100, "the plan is unchanged");
            return 2;
        }

        private static double Moved(RoadSubmission s, double z) => Math.Abs(s.Start.Z - z);

        private static RoadSubmission[] Line(string id, string prefab, double x, double z, int count) =>
            Enumerable.Range(0, count).Select(i => S(id + i, prefab, id + ":" + i, id + ":" + (i + 1), x + i * 100, z, x + (i + 1) * 100, z)).ToArray();

        private static RoadSubmission S(string id, string prefab, string a, string b, double ax, double az, double bx, double bz) =>
            new RoadSubmission("road " + id, id, id, prefab, a, b, new RoadPoint(ax, az),
                new RoadPoint(ax + (bx - ax) / 3, az + (bz - az) / 3), new RoadPoint(ax + (bx - ax) * 2 / 3, az + (bz - az) * 2 / 3), new RoadPoint(bx, bz));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new InvalidOperationException("Road spread: " + what);
        }
    }
}
