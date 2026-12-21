using System;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// <see cref="ParkingLots"/>: a mapped parking area of any shape is laid out as aisles with stalls on
    /// both sides, every stall inside the outline and clear of every aisle and every other stall.
    /// </summary>
    internal static class ParkingLotsTests
    {
        private static int _checks;

        public static int Run()
        {
            _checks = 0;
            var spec = new ParkingSpec();

            // A 60 m by 34 m rectangle: two modules of 16 m, so two aisles and four rows of stalls.
            RoadPoint[] rectangle = { P(0, 0), P(60, 0), P(60, 34), P(0, 34), P(0, 0) };
            ParkingLotLayout lot = ParkingLots.Layout(rectangle);
            Check(lot.Skipped.Length == 0 && lot.Aisles.Count(a => Math.Abs(a.A.Z - a.B.Z) < 1e-6) == 2, "a rectangle two modules wide gets two aisles along its long side");
            Check(lot.Aisles.Count == 3, "the two aisles are joined at one end");
            Check(lot.Stalls.Count >= 70 && lot.Stalls.Count <= 4 * 24, "four rows of stalls fill it (" + lot.Stalls.Count + ")");
            Sound(lot, spec, "rectangle");

            // A real lot is tighter than the game's marking (2.9 m by 5.9 m): two mapped aisles 17.4 m apart in a lot drawn
            // tight around its rows. Exact fitting keeps one row in four; with the closed end allowed 1 m past the outline
            // and 0.6 m into the row behind, all four rows are there.
            RoadPoint[] tight = { P(0, 0), P(60, 0), P(60, 33.8), P(0, 33.8), P(0, 0) };
            RoadPoint[][] tightAisles = { new[] { P(1, 8.2), P(59, 8.2) }, new[] { P(1, 25.6), P(59, 25.6) } };
            var game = new ParkingSpec { StallWidth = 2.9d, StallDepth = 5.9d };
            int exact = ParkingLots.Layout(tight, tightAisles, game).Stalls.Count;
            var loose = new ParkingSpec { StallWidth = 2.9d, StallDepth = 5.9d, Overhang = 1d, RowOverlap = 0.6d };
            ParkingLotLayout real = ParkingLots.Layout(tight, tightAisles, loose);
            Check(exact <= 40 && real.Stalls.Count == 4 * 20, "a tight real lot keeps its four rows with the game's larger stall (" + exact + " exact, " + real.Stalls.Count + " with the allowances)");
            Check(real.Stalls.All(st => real.Aisles.All(x => Math.Abs(st.Centre.Z - x.A.Z) < 1d || Math.Abs(st.Centre.Z - x.A.Z) >= game.AisleWidth / 2d + game.StallDepth / 2d - 1e-6)), "the allowances do not move a stall into an aisle");

            // Two ordinary rows and a wide service drive through the same parking lot.
            RoadPoint[] mixed = { P(0, 0), P(120, 0), P(120, 34), P(0, 34) };
            RoadPoint[][] drives = { new[] { P(1, 8.2), P(119, 8.2) }, new[] { P(1, 25.6), P(119, 25.6) },
                new[] { P(60, 0), P(60, 34) } };
            var widths = ParkingLots.Layout(mixed, drives, loose, (a, b) => a.X == b.X ? 22 : 6);
            var rows = widths.Stalls.Where(st => Math.Abs(st.HeadingZ) > 0.99).ToArray();
            Check(rows.Length >= 120 && rows.All(st => Math.Abs(st.Reach - 5.95) < 1e-6),
                "ordinary rows keep their own width beside a wide drive");
            Check(rows.All(st => Math.Abs(st.Centre.X - 60) >= 11 + loose.StallWidth / 2 - 0.01),
                "ordinary rows stay clear of the whole wide drive");
            var along = ParkingLots.Layout(mixed, new[] { new[] { P(1, 17), P(60, 17), P(119, 17) } },
                loose, (a, b) => a.X < 60 ? 6 : 14);
            Check(along.Stalls.Any(st => st.Centre.X < 60) && along.Stalls.Any(st => st.Centre.X > 60)
                && along.Stalls.All(st => Math.Abs(st.Reach - (st.Centre.X < 60 ? 5.95 : 9.95)) < 1e-6),
                "a change of width along one drive splits the rows and keeps attachment reach local");

            // An L shape: stalls stay out of the missing corner.
            RoadPoint[] ell = { P(0, 0), P(70, 0), P(70, 20), P(30, 20), P(30, 52), P(0, 52) };
            ParkingLotLayout bent = ParkingLots.Layout(ell);
            Check(bent.Skipped.Length == 0 && bent.Stalls.Count > 30, "an L-shaped lot is filled (" + bent.Stalls.Count + " stalls)");
            Check(bent.Stalls.All(s => !(s.Centre.X > 30 && s.Centre.Z > 20)), "no stall lies in the corner the lot does not have");
            Sound(bent, spec, "L shape");

            // A lot turned 30 degrees is laid out along its own long side, with the same number of stalls.
            double c = Math.Cos(Math.PI / 6), s = Math.Sin(Math.PI / 6);
            RoadPoint[] turned = rectangle.Select(p => P(p.X * c - p.Z * s + 500, p.X * s + p.Z * c - 200)).ToArray();
            ParkingLotLayout rotated = ParkingLots.Layout(turned);
            Check(rotated.Stalls.Count == lot.Stalls.Count, "a turned lot holds as many stalls as the same lot unturned (" + rotated.Stalls.Count + ")");
            Sound(rotated, spec, "turned rectangle");

            // A strip too narrow for a full module but wide enough for an aisle and one row.
            ParkingLotLayout strip = ParkingLots.Layout(new[] { P(0, 0), P(40, 0), P(40, 12.5), P(0, 12.5) });
            Check(strip.Skipped.Length == 0 && strip.Aisles.Count == 1 && strip.Stalls.Count >= 10, "a narrow strip gets one aisle with one row of stalls (" + strip.Stalls.Count + ")");
            Sound(strip, spec, "strip");

            // Too small for anything: reported, not silently dropped.
            ParkingLotLayout tiny = ParkingLots.Layout(new[] { P(0, 0), P(6, 0), P(6, 5), P(0, 5) });
            Check(tiny.Skipped.Length > 0 && tiny.Stalls.Count == 0, "a lot too small for an aisle says why it was left out");
            Check(ParkingLots.Layout(new[] { P(0, 0), P(5, 0) }).Skipped.Length > 0, "an outline that is not a shape says so");

            // A mapped aisle is used as it is, at its own angle.
            ParkingLotLayout mapped = ParkingLots.Layout(rectangle, new[] { new[] { P(5, 5), P(55, 29) } });
            Check(mapped.Aisles.Count == 1 && mapped.Aisles[0].Mapped && mapped.Stalls.Count > 10, "a mapped aisle carries the stalls (" + mapped.Stalls.Count + ")");
            Sound(mapped, spec, "mapped aisle");
            Check(ParkingLots.Layout(rectangle, new[] { new[] { P(200, 200), P(260, 200) } }).Aisles.All(a => !a.Mapped), "an aisle outside the lot is not this lot's aisle");

            // The download's reader: a closed surface lot with its aisle is laid out; a parking building and an open way are counted apart.
            string xml = "<osm>"
                + "<node id='1' lat='0' lon='0'/><node id='2' lat='0' lon='60'/><node id='3' lat='34' lon='60'/><node id='4' lat='34' lon='0'/>"
                + "<node id='5' lat='8' lon='4'/><node id='6' lat='8' lon='56'/>"
                + "<way id='10'><nd ref='1'/><nd ref='2'/><nd ref='3'/><nd ref='4'/><nd ref='1'/><tag k='amenity' v='parking'/></way>"
                + "<way id='11'><nd ref='5'/><nd ref='6'/><tag k='highway' v='service'/><tag k='service' v='parking_aisle'/></way>"
                + "<way id='12'><nd ref='1'/><nd ref='2'/><nd ref='3'/><nd ref='1'/><tag k='amenity' v='parking'/><tag k='parking' v='multi-storey'/></way>"
                + "<way id='13'><nd ref='1'/><nd ref='2'/><nd ref='3'/><tag k='amenity' v='parking'/></way>"
                + "</osm>";
            var raw = new ParkingAreas.RawParking();
            using (var stream = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml)))
                ParkingAreas.Read(stream, (lat, lon) => P(lon, lat), raw, System.Threading.CancellationToken.None);
            ParkingAreas areas = ParkingAreas.Build(raw, System.Threading.CancellationToken.None);
            Check(areas.Areas.Count == 1 && areas.Areas[0].SourceId == "osm:way:10" && areas.NotSurface == 1 && areas.NotClosed == 1, "the reader keeps the surface lot and counts the parking building and the open way");
            Check(areas.Areas[0].Layout.Aisles.Count == 1 && areas.Areas[0].Layout.Aisles[0].Mapped && areas.Areas[0].Layout.Stalls.Count > 20, "the lot is laid out on its mapped aisle");
            Check(areas.ReportLine().Contains("1 mapped surface lots") && areas.ReportLine().Contains("1 parking buildings"), "the report line counts them: " + areas.ReportLine());

            Check(ParkingAreas.DefaultLotLimit == 280 && ParkingAreas.DefaultStallLimit == 96_000 && ParkingAreas.DefaultStallsPerLotLimit == 1_500,
                "the parking trial budgets lots, total stalls and stalls per lot");
            var crowded = new ParkingAreas.RawParking();
            for (int id = 1; id <= 5; id++) crowded.Lots[id] = rectangle;
            const long largest = 6;
            crowded.Lots[largest] = rectangle.Select(p => P(2 * p.X, 2 * p.Z)).ToArray();
            crowded.Lots[7] = rectangle.Select(p => P(p.X / 100, p.Z / 100)).ToArray();
            ParkingAreas largeTrial = ParkingAreas.Build(crowded, System.Threading.CancellationToken.None);
            try
            {
                ParkingAreas.TrialLotLimit = 4;
                ParkingAreas limitedTrial = largeTrial.LimitTrial();
                Check(limitedTrial.Areas.Count == 4 && largeTrial.OutsideTrialLimit == 2 && largeTrial.LayoutSkipped == 1,
                    "the parking trial separates unusable lots from lots beyond its cap");
                Check(limitedTrial.Areas[0].WayId == largest && limitedTrial.Areas[1].WayId == 1,
                    "the largest lot gets priority, with a stable order for equal sizes");
                var results = new System.Collections.Generic.Dictionary<long, (int, string)>
                {
                    [largest] = (120, "120 linked stalls"), [1] = (0, "no usable pavement")
                };
                string[] lotNotes = largeTrial.TrialNotes(results, "stall limit reached").ToArray();
                Check(lotNotes.Length == 7 && lotNotes[0].EndsWith("osm:way:1: Skipped, no usable pavement", StringComparison.Ordinal)
                    && lotNotes[1].EndsWith("Skipped, stall limit reached", StringComparison.Ordinal)
                    && lotNotes[4].EndsWith("Skipped, outside the trial limit", StringComparison.Ordinal)
                    && lotNotes[5].EndsWith("Built, 120 linked stalls", StringComparison.Ordinal)
                    && lotNotes[6].EndsWith("Skipped, " + largeTrial.Areas[6].Layout.Skipped, StringComparison.Ordinal),
                    "each mapped surface lot has its own outcome and reason, including layout and game failures");
                var report = new ImportReport(new[] { new LayerReport(Layer.Roads, Array.Empty<ReportEntry>()) })
                    .WithNote(Layer.Roads, "Parking totals").WithNotes(Layer.Roads, lotNotes);
                Check(report.Layers.Single().Entries.Count == 0 && lotNotes.All(n => report.ToText().Contains(n) && report.ToJson().Contains(n))
                    && report.ToSummaryText(10).Contains("Parking totals") && !report.ToSummaryText(10).Contains("osm:way:"),
                    "the saved reports list lots without inflating the road counts or the panel");

                ParkingAreas.TrialLotLimit = 3; ParkingAreas.SmallestFirst = true;
                ParkingAreas smallest = largeTrial.LimitTrial();
                Check(smallest.Areas.Count == 3 && smallest.Areas.All(a => a.WayId != largest) && largeTrial.OutsideTrialLimit == largeTrial.Areas.Count - largeTrial.LayoutSkipped - 3,
                    "smallest first fills the lot limit without the largest lot and counts the rest as outside the limit");
                ParkingAreas.SmallestFirst = false; ParkingAreas.TrialStallLimit = 1;
                Check(largeTrial.LimitTrial().Areas.Count == 1, "a stall budget reached by the first lot stops the selection");
            }
            finally { ParkingAreas.ResetLimits(); }
            Check(ParkingAreas.TrialLotLimit == ParkingAreas.DefaultLotLimit && ParkingAreas.TrialStallLimit == ParkingAreas.DefaultStallLimit && !ParkingAreas.SmallestFirst,
                "the limits go back to the defaults");

            // Aisle roads for lots the roads leave without one. A street runs 20 m south of a lot with no mapped aisle;
            // a second such lot lies a kilometre from any street; a third has a mapped aisle the roads did not build.
            var catalogue = new WorldEngine.Core.Roads.RoadCatalogue("test", new[]
            {
                new WorldEngine.Core.Roads.RoadType("street", 12, 1, 1, false, false, true, false, null, null, null, null, 0),
                new WorldEngine.Core.Roads.RoadType("alley", 8, 1, 1, false, false, true, false, null, null, null, null, 0),
            });
            RoadSubmission Road(string id, RoadPoint a, RoadPoint b) => new RoadSubmission(id, "osm:way:" + id, id, "street", id + ":a", id + ":b", a,
                P(a.X + (b.X - a.X) / 3d, a.Z + (b.Z - a.Z) / 3d), P(a.X + (b.X - a.X) * 2d / 3d, a.Z + (b.Z - a.Z) * 2d / 3d), b);
            var plan = new RoadsPlan(new[] { Road("main", P(-100, -20), P(200, -20)), Road("north", P(-100, 300), P(200, 300)) });
            var lots = new ParkingAreas.RawParking();
            lots.Lots[20] = new[] { P(0, 0), P(60, 0), P(60, 34), P(0, 34), P(0, 0) };
            lots.Lots[21] = new[] { P(1000, 0), P(1060, 0), P(1060, 34), P(1000, 34), P(1000, 0) };
            lots.Lots[22] = new[] { P(0, 250), P(60, 250), P(60, 284), P(0, 284), P(0, 250) };
            lots.Aisles[30] = new[] { P(30, 300), P(30, 267), P(4, 267) };
            ParkingAreas drawn = ParkingAreas.Build(lots, System.Threading.CancellationToken.None);
            var entries = new System.Collections.Generic.List<ReportEntry>();
            string aisleNote = ParkingAisles.Apply(plan, drawn, catalogue, entries);
            ParkingArea near = drawn.Areas.Single(a => a.WayId == 20), far = drawn.Areas.Single(a => a.WayId == 21), unbuilt = drawn.Areas.Single(a => a.WayId == 22);
            RoadSubmission[] nearRoads = plan.Submissions.Where(r => r.SourceId == near.SourceId).ToArray();
            Check(near.DrawnAisles && near.Layout.Aisles.All(a => a.Mapped) && near.Layout.Stalls.Count >= 40, "a lot with no mapped aisle is laid out on drawn aisles (" + near.Layout.Stalls.Count + " stalls)");
            // Back to back on drawn aisles the stalls share one back line: overlapping, the game's markings drew two with the stripes
            // crossing both (Isla Mujeres, 2026-12-07).
            var backToBack = near.Layout.Stalls.SelectMany(a => near.Layout.Stalls.Where(b => a.HeadingX * b.HeadingX + a.HeadingZ * b.HeadingZ < -0.99)
                .Select(b => (b.Centre.X - a.Centre.X) * a.HeadingX + (b.Centre.Z - a.Centre.Z) * a.HeadingZ).Where(d => d > 0d && d < 7d)).ToArray();
            Check(backToBack.Length >= 10 && backToBack.All(d => d > 5.89d),
                "drawn aisles: back-to-back stalls share one back line (" + backToBack.Length + " pairs, closest " + (backToBack.Length == 0 ? 0 : backToBack.Min()).ToString("0.##") + " m apart)");
            Check(nearRoads.Length >= 3 && nearRoads.All(r => r.PrefabId == "alley"), "its aisles and an entrance are alley pieces in the roads' plan (" + nearRoads.Length + ")");
            RoadSubmission[] mainParts = plan.Submissions.Where(r => r.SourceId == "osm:way:main").ToArray();
            Check(mainParts.Length == 2 && mainParts[0].EndEndpoint == mainParts[1].StartEndpoint && mainParts[0].End.X == mainParts[1].Start.X && mainParts[0].End.Z == mainParts[1].Start.Z,
                "the street is split in two at the entrance");
            Check(nearRoads.Any(r => r.EndEndpoint == mainParts[0].EndEndpoint && r.End.X == mainParts[0].End.X && r.End.Z == mainParts[0].End.Z), "the entrance ends on the street's new joint, at the same point");
            var places = new System.Collections.Generic.Dictionary<string, RoadPoint>();
            bool same = true;
            foreach (RoadSubmission r in plan.Submissions)
                foreach ((string end, RoadPoint at) in new[] { (r.StartEndpoint, r.Start), (r.EndEndpoint, r.End) })
                {
                    if (places.TryGetValue(end, out RoadPoint known)) same &= known.X == at.X && known.Z == at.Z;
                    else places.Add(end, at);
                }
            Check(same, "every joint has one position");
            Check(!far.DrawnAisles && plan.Submissions.All(r => r.SourceId != far.SourceId) && aisleNote.Contains("1 lots have no aisle or street that near"), "a lot with no street within reach is left alone: " + aisleNote);
            RoadSubmission[] unbuiltRoads = plan.Submissions.Where(r => r.SourceId == unbuilt.SourceId).ToArray();
            Check(unbuiltRoads.Length >= 2 && plan.Submissions.Count(r => r.SourceId == "osm:way:north") == 2 && unbuiltRoads.Any(r => r.StartEndpoint.StartsWith("parking-join:") || r.EndEndpoint.StartsWith("parking-join:"))
                && unbuiltRoads.Any(r => Math.Abs(r.Start.X - 30) < 0.01 && Math.Abs(r.End.X - 30) < 0.01) && unbuilt.Layout.Stalls.Count > 20,
                "a mapped aisle the roads left out is built and joined where it meets the street (" + unbuiltRoads.Length + " pieces)");
            Check(entries.Count == 2 && entries.All(e => e.Outcome == Outcome.Approximated && e.Reason.Contains("alley pieces")), "the report names both lots' aisles as drawn by the mod");
            Check(drawn.ReportLine().Contains("2 on aisles the mod built"), "the report line counts the drawn lot: " + drawn.ReportLine());

            // A lot with a mapped aisle and a service drive inside it mapped without the aisle tag: stalls line both.
            RoadSubmission Alley(string id, params RoadPoint[] at) => new RoadSubmission(id, "osm:way:" + id, id, "alley", id + ":a", id + ":b", at[0],
                P(at[0].X + (at[1].X - at[0].X) / 3d, at[0].Z + (at[1].Z - at[0].Z) / 3d), P(at[0].X + (at[1].X - at[0].X) * 2d / 3d, at[0].Z + (at[1].Z - at[0].Z) * 2d / 3d), at[1]);
            var drivePlan = new RoadsPlan(new[] { Road("front", P(1900, -20), P(2200, -20)), Alley("aisle", P(2020, -20), P(2020, 60)), Alley("drive", P(2040, -20), P(2040, 60)) });
            var driveLots = new ParkingAreas.RawParking();
            driveLots.Lots[23] = new[] { P(2010, 0), P(2050, 0), P(2050, 60), P(2010, 60), P(2010, 0) };
            driveLots.Aisles[32] = new[] { P(2020, 2), P(2020, 58) };
            ParkingAreas driveAreas = ParkingAreas.Build(driveLots, System.Threading.CancellationToken.None);
            int onAisleOnly = driveAreas.Areas[0].Layout.Stalls.Count;
            string driveNote = ParkingAisles.Apply(drivePlan, driveAreas, catalogue, new System.Collections.Generic.List<ReportEntry>());
            ParkingArea driveLot = driveAreas.Areas[0];
            Check(driveNote.Contains("1 lots with mapped aisles also on the other alleys") && driveLot.Layout.Aisles.Any(a => Math.Abs(a.A.X - 2040) < 0.5 && Math.Abs(a.B.X - 2040) < 0.5)
                && driveLot.Layout.Stalls.Count > onAisleOnly + 10, "the service drive is an aisle too (" + onAisleOnly + " stalls on the mapped aisle, " + driveLot.Layout.Stalls.Count + " with the drive): " + driveNote);

            // Two slightly skewed rows square up while their entrance stays on the same street.
            RoadSubmission Piece(string id, string prefab, string start, string end, RoadPoint a, RoadPoint b) =>
                new RoadSubmission(id, "osm:way:" + id, id + ":" + start, prefab, start, end, a,
                    P((2 * a.X + b.X) / 3, (2 * a.Z + b.Z) / 3), P((a.X + 2 * b.X) / 3, (a.Z + 2 * b.Z) / 3), b);
            RoadSubmission south = Piece("access", "street", "south", "entrance", P(0, -30), P(0, 12));
            RoadSubmission north = Piece("access", "street", "entrance", "north", P(0, 12), P(0, 62));
            RoadSubmission lower = Piece("lower", "alley", "entrance", "lower-end", P(0, 12), P(96, 18));
            RoadSubmission upper = Piece("upper", "alley", "upper-start", "upper-end", P(4, 32), P(96, 29));
            var squarePlan = new RoadsPlan(new[] { south, north, lower, upper });
            var squareLots = new ParkingAreas.RawParking();
            squareLots.Lots[24] = new[] { P(-1, 0), P(100, 0), P(100, 47), P(-1, 47), P(-1, 0) };
            var squareAreas = ParkingAreas.Build(squareLots, System.Threading.CancellationToken.None);
            var squareReport = new System.Collections.Generic.List<ReportEntry>();
            ParkingAisles.Apply(squarePlan, squareAreas, catalogue, squareReport);
            double Slope(RoadSubmission piece) => (piece.End.Z - piece.Start.Z) / (piece.End.X - piece.Start.X);
            Check(Math.Abs(Slope(lower) - Slope(upper)) < 1e-6, "mapped rows are drawn parallel to their lot's grid");
            Check(lower.StartEndpoint == south.EndEndpoint && north.StartEndpoint == south.EndEndpoint
                && lower.Start.X == 0 && north.Start.X == 0 && south.End.X == 0
                && lower.Start.Z == south.End.Z && lower.Start.Z == north.Start.Z && Math.Abs(lower.Start.Z - 12) > 0.1,
                "the road and aisle keep the same junction, shifted along the street");
            Check(squareReport.Any(e => e.Outcome == Outcome.Approximated && e.Reason.Contains("straightened")),
                "the Import report accounts for straightened mapped aisles");

            var boundedLots = new ParkingAreas.RawParking();
            boundedLots.Lots[25] = new[] { P(-5, 0), P(610, 0), P(610, 170), P(-5, 170), P(-5, 0) };
            var longAisles = new[]
            {
                Piece("long-a", "alley", "long-a-start", "long-a-end", P(0, 25), P(600, 25)),
                Piece("long-b", "alley", "long-b-start", "long-b-end", P(0, 55), P(600, 55)),
                Piece("long-c", "alley", "long-c-start", "long-c-end", P(0, 85), P(600, 85)),
                Piece("long-skew", "alley", "skew-start", "skew-end", P(0, 115), P(600, 155))
            };
            var notes = new System.Collections.Generic.List<string>();
            ParkingAisles.Apply(new RoadsPlan(longAisles), ParkingAreas.Build(boundedLots, System.Threading.CancellationToken.None),
                catalogue, new System.Collections.Generic.List<ReportEntry>(), note: notes.Add);
            Check(longAisles[3].Start.Z == 115 && longAisles[3].End.Z == 155
                && notes.Any(n => n.Contains("more than 10 m sideways") && n.Contains("osm:way:long-skew")),
                "a run over the sideways cap keeps its course and is reported");

            var clearLots = new ParkingAreas.RawParking();
            clearLots.Lots[26] = new[] { P(-5, 0), P(195, 0), P(195, 41), P(-5, 41), P(-5, 0) };
            RoadSubmission clear = Piece("clear", "alley", "clear-start", "clear-end", P(0, 31), P(100, 40));
            var clearPlan = new RoadsPlan(new[]
            {
                Piece("axis", "alley", "axis-start", "axis-end", P(0, 12), P(190, 12)),
                clear,
                Piece("neighbour", "street", "neighbour-start", "neighbour-end", P(-15, 42.6), P(7, 42.6)),
            });
            notes.Clear();
            ParkingAisles.Apply(clearPlan, ParkingAreas.Build(clearLots, System.Threading.CancellationToken.None),
                catalogue, new System.Collections.Generic.List<ReportEntry>(), note: notes.Add);
            Check(clear.Start.Z == 31 && clear.End.Z == 40
                && notes.Any(n => n.Contains("overlap another road") && n.Contains("osm:way:clear")),
                "a run that would overlap a nearby road keeps its course and is reported");

            // A hand-traced aisle wobbles; the rows beside it stay straight (Health Sciences Drive, Davis: rows were wavy).
            var wobbly = new System.Collections.Generic.List<RoadPoint>();
            for (int i = 0; i <= 6; i++) wobbly.Add(P(3000 + (i % 2 == 0 ? 0.3 : -0.3), 2 + i * 10));
            ParkingLotLayout waves = ParkingLots.Layout(new[] { P(2985, 0), P(3015, 0), P(3015, 64), P(2985, 64) }, new[] { wobbly }, ParkingAisles.GameSpec());
            double[] east = waves.Stalls.Where(st => st.Centre.X > 3000).Select(st => st.Centre.X).ToArray(), west = waves.Stalls.Where(st => st.Centre.X < 3000).Select(st => st.Centre.X).ToArray();
            Check(east.Length >= 15 && west.Length >= 15 && east.Max() - east.Min() < 0.01 && west.Max() - west.Min() < 0.01,
                "the rows beside a wobbling aisle are straight (" + east.Length + " east, spread " + (east.Length == 0 ? 0 : east.Max() - east.Min()).ToString("0.###") + " m; " + west.Length + " west, spread " + (west.Length == 0 ? 0 : west.Max() - west.Min()).ToString("0.###") + " m)");

            // Back-to-back rows of neighbouring aisles line up stripe to stripe, though one aisle is traced the other way and a little
            // askew (Isla Mujeres: each run had its own grid, so the stripes of back-to-back rows stood out of step and crossed).
            double module = 6d + 2d * 5.9d - 0.6d;
            ParkingLotLayout pair = ParkingLots.Layout(new[] { P(3998, 0), P(4038, 0), P(4038, 120), P(3998, 120) },
                new[] { new[] { P(4010, 2), P(4010, 118) }, new[] { P(4010 + module + 0.25, 118), P(4010 + module - 0.25, 2) } }, ParkingAisles.GameSpec());
            ParkingStall[] backA = pair.Stalls.Where(st => st.Centre.X > 4012 && st.Centre.X < 4019).ToArray();
            ParkingStall[] backB = pair.Stalls.Where(st => st.Centre.X > 4019 && st.Centre.X < 4025).ToArray();
            // Measured along the row (square to the stall's heading): the lot's axis may lean a fraction of a degree.
            double worst = backA.Length == 0 || backB.Length == 0 ? double.MaxValue
                : backA.Max(a => backB.Min(b => Math.Abs(-(b.Centre.X - a.Centre.X) * a.HeadingZ + (b.Centre.Z - a.Centre.Z) * a.HeadingX)));
            Check(backA.Length >= 30 && backB.Length >= 30 && worst < 0.01,
                "back-to-back rows line up (" + backA.Length + " and " + backB.Length + " stalls, worst step " + worst.ToString("0.###") + " m)");

            // A road joining the lot to a street carries the aisle although its middle lies outside the lot (Isla Mujeres:
            // taken for a street, it made the lot's aisle 8 m wide and the lot held 224 stalls of 254).
            var lotAisle = new[] { new ParkingAisle(P(0, 0), P(0, 30), true) };
            Check(ParkingAisles.CarriesAisle(new[] { P(0, 20), P(0, 60) }, lotAisle, 2d), "a road running on from the lot's aisle out to the street carries the aisle");
            Check(!ParkingAisles.CarriesAisle(new[] { P(-20, 15), P(20, 15) }, lotAisle, 2d), "a road crossing the aisle does not carry it");
            Check(!ParkingAisles.CarriesAisle(new[] { P(5, 0), P(5, 30) }, lotAisle, 2d), "a road beside the aisle does not carry it");
            Check(!ParkingAisles.CarriesAisle(new[] { P(0, 20), P(0, 60) }, new[] { new ParkingAisle(P(0, 0), P(0, 30), false) }, 2d), "an aisle the layout drew is no built road's");

            Console.WriteLine("Parking lots tests: PASS (" + _checks + " checks)");
            return _checks;
        }

        /// <summary>Every stall lies inside the outline, off every aisle's drive width, and on no other stall.</summary>
        private static void Sound(ParkingLotLayout lot, ParkingSpec spec, string name)
        {
            RoadPoint[] ring = lot.Outline.ToArray();
            Check(lot.Stalls.All(st => Corners(st, spec).All(p => ParkingLots.Inside(ring, p))), name + ": every stall lies inside the outline");
            Check(lot.Stalls.All(st => lot.Aisles.All(a => Corners(st, spec).All(p => ToSegment(p, a.A, a.B) >= spec.AisleWidth / 2d - 0.02d))), name + ": no stall reaches into an aisle");
            bool apart = true;
            for (int i = 0; i < lot.Stalls.Count; i++)
                for (int j = i + 1; j < lot.Stalls.Count; j++)
                {
                    double d = Math.Sqrt(Math.Pow(lot.Stalls[i].Centre.X - lot.Stalls[j].Centre.X, 2) + Math.Pow(lot.Stalls[i].Centre.Z - lot.Stalls[j].Centre.Z, 2));
                    if (d < spec.StallWidth - 0.02d) apart = false;
                }
            Check(apart, name + ": no two stalls share ground");
        }

        private static RoadPoint[] Corners(ParkingStall st, ParkingSpec spec)
        {
            double nx = st.HeadingX, nz = st.HeadingZ, ux = nz, uz = -nx, hw = spec.StallWidth / 2d - 0.01d, hd = spec.StallDepth / 2d - 0.01d;
            return new[]
            {
                P(st.Centre.X + ux * hw + nx * hd, st.Centre.Z + uz * hw + nz * hd), P(st.Centre.X - ux * hw + nx * hd, st.Centre.Z - uz * hw + nz * hd),
                P(st.Centre.X + ux * hw - nx * hd, st.Centre.Z + uz * hw - nz * hd), P(st.Centre.X - ux * hw - nx * hd, st.Centre.Z - uz * hw - nz * hd)
            };
        }

        private static double ToSegment(RoadPoint p, RoadPoint a, RoadPoint b)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
            double t = Math.Max(0d, Math.Min(1d, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
            return Math.Sqrt(Math.Pow(p.X - a.X - dx * t, 2) + Math.Pow(p.Z - a.Z - dz * t, 2));
        }

        private static RoadPoint P(double x, double z) => new RoadPoint(x, z);

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("FAIL  " + what);
            _checks++;
        }
    }
}
