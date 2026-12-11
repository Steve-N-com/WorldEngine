using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Ticket-118. <see cref="Run"/>: the drivability check on small hand-made networks (in the suite).
    /// <see cref="Places"/>: "drivability [place ...] [--overpass file] [--report file]" plans recorded places
    /// at Everything and prints the summary (a baseline only; it never fails).
    /// </summary>
    internal static class DrivabilityTests
    {
        public static int Run()
        {
            int checks = 0;
            void Check(bool ok, string what) { if (!ok) throw new Exception("Drivability: " + what); checks++; }

            // An H of primary roads planned exactly as mapped: nothing to report, every pair kept.
            Drivability.Result same = Drivability.Analyze(H(dropMiddle: false));
            Check(same.Incidents.Count == 0, "an exact plan has no incidents, got " + string.Join("; ", same.Incidents.Select(i => i.Kind + " " + i.Text)));
            Check(same.OdOsm == 2 && same.OdPlanKept == 2, "an exact plan keeps both pairs between the two junctions");

            // The middle piece left out as too short: one lost edge with its cause, and both pairs lost to that cause.
            Drivability.Result dropped = Drivability.Analyze(H(dropMiddle: true));
            const string shortCause = "short piece left out (RoadsCleanup.PreCheck)";
            Check(dropped.Of(Drivability.LostEdge).Count() == 1 && dropped.Of(Drivability.LostEdge).Single().Cause == shortCause, "the dropped middle piece is a lost edge left out as too short");
            Check(dropped.OdPlanKept == 0 && dropped.OdLostByCause[shortCause] == 2, "both pairs are lost, and charged to the short piece");

            var missing = H(dropMiddle: true);
            Node(missing, "X1", 100, 0); Node(missing, "X2", 300, 0);
            PieceOf(missing, "osm:way:6", "X1", "X2");
            missing.Reasons["osm:way:6"] = (Outcome.Approximated, "crosses road osm:way:2 at ground level near (200, 0) without a junction");
            Check(Drivability.Analyze(missing).Of(Drivability.LostEdge).Any(i => i.Text.Contains("osm:way:2", StringComparison.Ordinal)),
                "a crossing warning does not make the crossing road a substitute for a missing road");

            // A ramp mapped as a bridge ending beside a street junction it does not meet, planned onto that junction.
            var join = new Drivability.Net();
            Node(join, "M", 100, 0); Node(join, "A", 0, 0); Node(join, "B", 200, 0); Node(join, "S", 100, -100); Node(join, "P", 100, 6); Node(join, "Q", 100, 150);
            Edge(join, "r1", "osm:way:1", "A", "M", "residential"); Edge(join, "r2", "osm:way:1", "M", "B", "residential"); Edge(join, "s", "osm:way:2", "S", "M", "residential");
            Edge(join, "q", "osm:way:3", "Q", "P", "motorway_link", level: 1);
            PieceOf(join, "osm:way:1", "A", "M"); PieceOf(join, "osm:way:1", "M", "B"); PieceOf(join, "osm:way:2", "S", "M");
            PieceOf(join, "osm:way:3", "Q", "M", endAt: (100, 0));
            Drivability.Result joined = Drivability.Analyze(join);
            Check(joined.Of(Drivability.Join).Count() == 1 && joined.Of(Drivability.Join).Single().Text.Contains("different OSM levels"), "a ramp planned onto a junction it only passes is an unexpected join across levels");

            // A bridge over a street, both planned at the street's height with no shared node: the game will join them.
            var cross = new Drivability.Net();
            Node(cross, "A", 0, 0); Node(cross, "B", 200, 0); Node(cross, "C", 100, -100); Node(cross, "D", 100, 100);
            Edge(cross, "ab", "osm:way:1", "A", "B", "secondary"); Edge(cross, "cd", "osm:way:2", "C", "D", "secondary", level: 1);
            PieceOf(cross, "osm:way:1", "A", "B", height: 10); PieceOf(cross, "osm:way:2", "C", "D", height: 13, level: 1);
            Drivability.Result crossed = Drivability.Analyze(cross);
            Check(crossed.Of(Drivability.GradeJoin).Count() == 1 && crossed.Of(Drivability.GradeJoin).Single().Cause.StartsWith("OSM grade-separated, planned too close", StringComparison.Ordinal),
                "a bridge planned 3 m over the street it crosses is a grade problem");
            cross.Pieces[1].Heights = Enumerable.Repeat(18.5, cross.Pieces[1].Heights!.Length).ToArray();
            Check(Drivability.Analyze(cross).Of(Drivability.GradeJoin).Count() == 0, "a bridge 8.5 m over the street is not");

            // A one-way street planned the other way round.
            var rev = new Drivability.Net();
            Node(rev, "A", 0, 0); Node(rev, "B", 200, 0);
            Edge(rev, "ab", "osm:way:1", "A", "B", "residential", oneWay: 1);
            PieceOf(rev, "osm:way:1", "B", "A", oneWay: true);
            Check(Drivability.Analyze(rev).Of(Drivability.Reversed).Count() == 1, "a one-way piece against its mapped direction is reversed");

            // Ticket-120: a one-way loop (a drop-off) whose two legs run 4 m apart, each planned its own way:
            // the other leg's piece is not a reversal of this one.
            var loop = new Drivability.Net();
            Node(loop, "A", 0, 0); Node(loop, "B", 200, 0); Node(loop, "A2", 0, 4); Node(loop, "B2", 200, 4);
            Edge(loop, "out", "osm:way:1", "A", "B", "service", oneWay: 1); Edge(loop, "back", "osm:way:1", "B2", "A2", "service", oneWay: 1);
            PieceOf(loop, "osm:way:1", "A", "B", oneWay: true); PieceOf(loop, "osm:way:1", "B2", "A2", oneWay: true);
            Check(Drivability.Analyze(loop).Of(Drivability.Reversed).Count() == 0, "the legs of a one-way loop planned as mapped are not reversed");
            return checks;
        }

        private static Drivability.Net H(bool dropMiddle)
        {
            var net = new Drivability.Net();
            Node(net, "A", 0, 0); Node(net, "J1", 100, 0); Node(net, "J2", 300, 0); Node(net, "B", 400, 0); Node(net, "C1", 100, 100); Node(net, "C2", 300, 100);
            Edge(net, "a", "osm:way:1", "A", "J1", "primary"); Edge(net, "m", "osm:way:2", "J1", "J2", "primary"); Edge(net, "b", "osm:way:3", "J2", "B", "primary");
            Edge(net, "c1", "osm:way:4", "J1", "C1", "primary"); Edge(net, "c2", "osm:way:5", "J2", "C2", "primary");
            PieceOf(net, "osm:way:1", "A", "J1"); PieceOf(net, "osm:way:3", "J2", "B"); PieceOf(net, "osm:way:4", "J1", "C1"); PieceOf(net, "osm:way:5", "J2", "C2");
            if (dropMiddle) net.Reasons["osm:way:2"] = (Outcome.Skipped, "a 10.0 m piece between two junctions is shorter than CS2 can build (16.3 m for Small Road, and no narrower road type fits), so it was left out rather than forced");
            else PieceOf(net, "osm:way:2", "J1", "J2");
            return net;
        }

        private static void Node(Drivability.Net net, string id, double x, double z) => net.OsmNodes[id] = new RoadPoint(x, z);

        private static void Edge(Drivability.Net net, string id, string source, string from, string to, string highway, int level = 0, int oneWay = 0) =>
            net.OsmEdges.Add(new Drivability.OsmEdge { Id = id, SourceId = source, From = from, To = to, Line = new[] { net.OsmNodes[from], net.OsmNodes[to] }, Highway = highway, Level = level, OneWay = oneWay });

        private static void PieceOf(Drivability.Net net, string source, string start, string end, (double, double)? endAt = null, double? height = null, int level = 0, bool oneWay = false)
        {
            RoadPoint a = net.OsmNodes[start], d = endAt.HasValue ? new RoadPoint(endAt.Value.Item1, endAt.Value.Item2) : net.OsmNodes[end];
            var line = Enumerable.Range(0, 17).Select(i => new RoadPoint(a.X + (d.X - a.X) * i / 16, a.Z + (d.Z - a.Z) * i / 16)).ToArray();
            net.Pieces.Add(new Drivability.Piece { SourceId = source, Start = start, End = end, Line = line, OneWay = oneWay, Level = level, Heights = height.HasValue ? Enumerable.Repeat(height.Value, 17).ToArray() : null });
            if (!net.Reasons.ContainsKey(source)) net.Reasons[source] = (Outcome.Built, string.Empty);
        }

        internal static string ClearanceClasses(RoadsPlan plan, Drivability.Net net)
        {
            var links = net.OsmEdges.Where(e => e.Highway.EndsWith("_link", StringComparison.Ordinal))
                .Select(e => e.SourceId).ToHashSet(StringComparer.Ordinal);
            string[] classes = { "interchange ramp", "bridge approach", "stacked parallel", "road over road" };
            var counts = plan.ClearanceConflicts.GroupBy(Classify).ToDictionary(g => g.Key, g => g.Count());
            return "Clearance by class (planned edge pairs): " + string.Join(", ",
                classes.Select(c => c + " " + counts.GetValueOrDefault(c)));

            string Classify(RoadClearanceConflict c)
            {
                var a = c.Upper;
                var b = c.Lower;
                if (links.Contains(a.SourceId) || links.Contains(b.SourceId)) return classes[0];
                if (a.Level > 0 && !plan.SourceLevels.ContainsKey(a.SourceId)
                    || b.Level > 0 && !plan.SourceLevels.ContainsKey(b.SourceId)) return classes[1];
                double ax = a.End.X - a.Start.X, az = a.End.Z - a.Start.Z;
                double bx = b.End.X - b.Start.X, bz = b.End.Z - b.Start.Z;
                double angle = Math.Atan2(Math.Abs(ax * bz - az * bx), Math.Abs(ax * bx + az * bz));
                return angle < 25 * Math.PI / 180 ? classes[2] : classes[3];
            }
        }

        // ---------------- the place diagnostic ----------------

        public static async Task<int> Places(string[] args)
        {
            string? overpass = null, reportTxt = null, cache = null;
            bool summaryOnly = false, timingOnly = false, checkBumps = false;
            Smoothing smoothing = Smoothing.Light;
            DetailLevel detail = DetailLevel.Everything;
            var names = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--overpass" && i + 1 < args.Length) overpass = args[++i];
                else if (args[i] == "--summary") summaryOnly = true;
                else if (args[i] == "--timing") timingOnly = true;
                else if (args[i] == "--check-bumps") checkBumps = true;
                else if (args[i] == "--strong") smoothing = Smoothing.Strong;
                else if (args[i] == "--main") detail = DetailLevel.MainRoads;
                else if (args[i] == "--cache" && i + 1 < args.Length) cache = args[++i];
                else if (args[i] == "--report" && i + 1 < args.Length) reportTxt = args[++i];
                else names.Add(args[i] == "sf" ? "san-francisco" : args[i]);
            }
            if (names.Count == 0) names.AddRange(new[] { "honolulu", "san-francisco", "davis", "monaco" });
            var all = new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Innsbruck, TestPlaces.Amsterdam, TestPlaces.MountHoreb, TestPlaces.Yosemite, TestPlaces.Monaco, TestPlaces.ElkGrove, TestPlaces.Honolulu, TestPlaces.Atlanta, TestPlaces.HonoluluCity, TestPlaces.NewYork, TestPlaces.Chongqing };
            foreach (string name in names)
            {
                TestPlace place = all.Single(p => p.Name == name);
                // Ticket-128: a place with no recording (Atlanta) is planned from a download cache read in place
                // (e.g. the game's own; read only, nothing copied or committed).
                ISourceData? recorded = Directory.Exists(Path.Combine(TestPlaces.RecordingFolder(place), "requests"))
                    ? TestPlaces.OpenRecording(place)
                    : cache != null ? new RecordedSourceData(cache, allowSameArea: true) : TestPlaces.OpenRecording(place);
                if (recorded == null) continue;
                // The Honolulu recording holds no Overpass answer (roads come from tiles); an Overpass answer
                // for the same centre can be given, e.g. a copy of the game cache's answer (read-only copy).
                // "--overpass honolulu=file,atlanta=file" gives each place its own; a bare file is Honolulu's.
                string? own = overpass?.Split(',').Select(p => p.Split(new[] { '=' }, 2)).Where(p => p.Length == 2 ? p[0] == name : name == "honolulu").Select(p => p[p.Length - 1]).FirstOrDefault();
                ISourceData source = own != null ? new WithOverpass(recorded, own) : recorded;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                (Drivability.Net net, ImportResult result, ImportRequest request) = await Plan(place, source,
                    gameSettings: checkBumps || smoothing == Smoothing.Strong || Environment.GetEnvironmentVariable("WORLDENGINE_GAME_SETTINGS") == "1",
                    planTime: time => Console.WriteLine(FormattableString.Invariant($"Import planning {name} at {detail}: {time.TotalSeconds:0.00} s")), detail: detail, smoothing: smoothing);
                if (timingOnly) continue;
                // WORLDENGINE_NEAR="x,z;x,z": the OSM edges and planned pieces within 60 m of each point, for looking into one place.
                // WORLDENGINE_NEAR="ll:lat,lon" takes a latitude and longitude instead.
                foreach (string pt in (Environment.GetEnvironmentVariable("WORLDENGINE_NEAR") ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var xz = pt.Replace("ll:", "").Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                    if (pt.StartsWith("ll:", StringComparison.Ordinal)) { var m = GoToTargets.ToMap(request, xz[0], xz[1]); xz = new[] { (double)m.X, (double)m.Z }; }
                    var c = new RoadPoint(xz[0], xz[1]);
                    double Dd(RoadPoint q) => Math.Sqrt((q.X - c.X) * (q.X - c.X) + (q.Z - c.Z) * (q.Z - c.Z));
                    Console.WriteLine("near " + c + ":");
                    var nearbyEdges = net.OsmEdges.Where(e => e.Line.Any(q => Dd(q) < 60)).ToArray();
                    foreach (var e in nearbyEdges)
                        Console.WriteLine("  osm " + e.SourceId + " " + e.Highway + " '" + e.Name + "' L" + e.Level + " ow" + e.OneWay + " " + e.From + "(" + net.OsmNodes[e.From] + ") -> " + e.To + "(" + net.OsmNodes[e.To] + ")");
                    foreach (var p in net.Pieces.Where(p => p.Line.Any(q => Dd(q) < 60)))
                        Console.WriteLine("  plan " + p.SourceId + " '" + p.Name + "' L" + p.Level + (p.OneWay ? " oneway " : " ") + p.Prefab + " " + p.Start + "(" + p.Line[0] + ") -> " + p.End + "(" + p.Line[p.Line.Length - 1] + ")"
                            + (p.Heights != null ? " h " + p.Heights[0].ToString("0.0", CultureInfo.InvariantCulture) + ".." + p.Heights[p.Heights.Length / 2].ToString("0.0", CultureInfo.InvariantCulture) + ".." + p.Heights[p.Heights.Length - 1].ToString("0.0", CultureInfo.InvariantCulture) : ""));
                    var nearbySources = nearbyEdges.Select(e => e.SourceId).ToHashSet(StringComparer.Ordinal);
                    foreach (var kv in net.Reasons.Where(kv => nearbySources.Contains(kv.Key)))
                        Console.WriteLine("  report " + kv.Key + " " + kv.Value.Outcome + ": " + kv.Value.Reason);
                }
                RoadsPlan plan = result.Plan.Roads!;
                Console.WriteLine(plan.StreetScoreNote);
                Console.WriteLine(plan.HighwayScoreNote);
                var bumps = RoadBumpsTests.Score(net);
                if (checkBumps || Environment.GetEnvironmentVariable("WORLDENGINE_WET_POINTS") == "1")
                {
                    var wet = RoadBumpsTests.WetPoints(net, result.Plan, request.RoadCatalogue!);
                    Console.WriteLine($"Wet road centre-line points: {wet.Wet} ({wet.HighwayWet} highway)");
                    if (checkBumps) RoadBumpsTests.CheckWetPoints(name, wet, smoothing);
                }
                if (checkBumps)
                {
                    RoadBumpsTests.CheckPlace(name, bumps, smoothing);
                    if (name == "honolulu-city") RoadBumpsTests.CheckNimitzCrossing(net, plan);
                }
                else Console.WriteLine("Road bumps (all reversals, all humps, highway reversals, highway humps) " + bumps);
                string? dump = Environment.GetEnvironmentVariable("WORLDENGINE_PROFILE_DUMP");
                if (dump != null)
                {
                    using var writer = File.CreateText(Path.Combine(dump, name + ".tsv"));
                    for (int i = 0; i < plan.Submissions.Count; i++)
                    {
                        var piece = plan.Submissions[i];
                        var profile = net.Pieces[i];
                        writer.WriteLine(FormattableString.Invariant($"{piece.PieceId}	{piece.StartEndpoint}	{piece.EndEndpoint}	{piece.Level}	{piece.PrefabId}	")
                            + string.Join(";", profile.Line.Select((p, j) => FormattableString.Invariant($"{p.X},{profile.Heights![j]},{p.Z}"))));
                    }
                }
                if (Environment.GetEnvironmentVariable("WORLDENGINE_RAMP_OUTLINES") == "1")
                    HighwayOutlineAudit.Print(net, request.RoadCatalogue!, plan.SourceContext!);
                LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
                // WORLDENGINE_WAYS="id,id": the planned pieces of those OSM ways, with their end elevations (ticket-121).
                foreach (string way in (Environment.GetEnvironmentVariable("WORLDENGINE_WAYS") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    foreach (WaterCrossing c in plan.WaterCrossings.Where(c => c.Features.Any(f => f.StartsWith("road osm:way:" + way + " ", StringComparison.Ordinal))))
                        Console.WriteLine(FormattableString.Invariant($"  crossing {way} {c.Kind} {c.LengthMetres:F1} m, built {c.Built}: {c.LeftOut ?? c.NotBridged}"));
                    foreach (RoadSubmission s in plan.Submissions.Where(s => s.SourceId == "osm:way:" + way))
                        Console.WriteLine("  way " + s.SourceId + " L" + s.Level + " " + s.StartEndpoint + " (" + s.Start + ") elevation " + s.StartElevationMetres.ToString("0.0", CultureInfo.InvariantCulture)
                            + " -> " + s.EndEndpoint + " (" + s.End + ") elevation " + s.EndElevationMetres.ToString("0.0", CultureInfo.InvariantCulture));
                }
                if (plan.AdjustedShoreTransitions.Count != 0)
                    Console.WriteLine("adjusted dry bridge ends: " + string.Join(", ", plan.AdjustedShoreTransitions.OrderBy(id => id, StringComparer.Ordinal)));
                Console.WriteLine("raised road pieces: " + plan.Submissions.Count(s => s.Level > 0));
                ShortDeadEndSummary(report);
                Drivability.Result r = Drivability.Analyze(net, attributeOds: Environment.GetEnvironmentVariable("WORLDENGINE_DRIVABILITY_TOTALS") != "1",
                    attributeJoins: !summaryOnly, routeTrace: Environment.GetEnvironmentVariable("WORLDENGINE_ROUTE_TRACE"));
                Console.WriteLine(FormattableString.Invariant($"Highway OD pairs lost {r.HighwayOdLost}"));
                if (Environment.GetEnvironmentVariable("WORLDENGINE_HIGHWAY_DIAGNOSE") == "1")
                    foreach (var reason in net.Reasons.Where(p => p.Value.Outcome == Outcome.Skipped &&
                        (p.Value.Reason.Contains("bridge was not built") || p.Value.Reason.Contains("tunnel was not built"))))
                        Console.WriteLine("  grade skip " + reason.Key + " " + reason.Value.Reason);
                RoadPoint? focus = null;
                if (name == "honolulu") { var m = GoToTargets.ToMap(request, 21.3125, -157.8556); focus = new RoadPoint(m.X, m.Z); } // H-1 / Pali Highway / School Street
                if (name == "atlanta") { var m = GoToTargets.ToMap(request, 33.7487, -84.3894); focus = new RoadPoint(m.X, m.Z); } // Downtown Connector / I-20
                if (name == "san-francisco") { var m = GoToTargets.ToMap(request, 37.7694, -122.4178); focus = new RoadPoint(m.X, m.Z); } // Central Freeway / US 101
                Console.WriteLine(Drivability.Summary(name + " (" + plan.Source + ", " + plan.Submissions.Count + " pieces, planned+checked in " + timer.Elapsed.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " s)", r, 3, focus, 350));
                if (summaryOnly) continue;
                var folds = ShapeModel.Predict(plan.Submissions, ShapeModel.Widths(RoadsLayerTests.FixtureCatalogue()));
                // Ticket-120: folds on roads whose short piece was kept connected (lengthened, or its ends merged).
                var kept = new HashSet<string>(report.Entries.Where(e => e.Reason.Contains("lengthened") || e.Reason.Contains("so they stay connected") || e.Reason.Contains("short piece could be built")).Select(e => e.Feature), StringComparer.Ordinal);
                Console.WriteLine("forced/at-risk pieces (plan side): report Forced " + report.Entries.Count(e => e.Outcome == Outcome.Forced)
                    + "; clearance conflicts " + plan.ClearanceConflicts.Count + "; shape-model folds " + folds.Count
                    + " (" + folds.Count(f => kept.Contains(f.Piece.Feature)) + " on roads whose short piece was kept connected)");
                Console.WriteLine(ClearanceClasses(plan, net));
                // Ticket-125: the game's own fold rule (GameShape, node offset 0.5 m where the catalogue has none), by class.
                Console.WriteLine(GameShapeClasses(plan.Submissions, request.RoadCatalogue!, result.Plan.Terrain));
                Func<double, double, double>? ground = result.Plan.Terrain is TerrainPlan terrain ? terrain.HeightAt : null;
                var legacyPlacement = CourseConnections.Predict(plan.Submissions, request.RoadCatalogue!, ground, allowOverlapConnections: true);
                var explicitPlacement = CourseConnections.Predict(plan.Submissions, request.RoadCatalogue!, ground, allowOverlapConnections: false);
                Console.WriteLine($"placement estimate (legacy -> explicit): endpoint rebindings {legacyPlacement.MovedEnds} -> {explicitPlacement.MovedEnds}, "
                    + $"junction cuts {legacyPlacement.ExtraCuts} -> {explicitPlacement.ExtraCuts}, "
                    + $"course cuts {legacyPlacement.CourseCuts} -> {explicitPlacement.CourseCuts}");
                if (Environment.GetEnvironmentVariable("WORLDENGINE_PARALLEL") == "1") Console.WriteLine(ParallelArms(plan.Submissions, request.RoadCatalogue!, net));
                foreach (var g in report.Entries.Where(e => e.Outcome == Outcome.Forced).GroupBy(e => ForcedCause(e.Reason)).OrderByDescending(g => g.Count()))
                {
                    Console.WriteLine("  " + g.Count().ToString(CultureInfo.InvariantCulture).PadLeft(6) + "  " + g.Key);
                    foreach (ReportEntry e in g) Console.WriteLine("          forced " + e.Feature + ": " + e.Reason);
                }
                if (Environment.GetEnvironmentVariable("WORLDENGINE_FORCED") == "1")
                    foreach (ReportEntry e in report.Entries.Where(e => e.Outcome == Outcome.Forced)) Console.WriteLine("  forced: " + e.Feature + ": " + e.Reason);
                foreach (ReportEntry e in result.Report.Layers.Where(l => l.Layer == Layer.Water).SelectMany(l => l.Entries).Where(e => e.Reason.Contains("narrowed beside the road")))
                    Console.WriteLine("  narrowed: " + e.Feature + ": " + e.Reason);
                // Ticket-122: ground roads with planned lake, river or creek water over their outline (WaterRoadsDiagnostics.Wettest).
                if (result.Plan.Water != null && result.Plan.Terrain != null && request.RoadCatalogue != null)
                {
                    Func<RoadSubmission, double> width = ShapeModel.Widths(request.RoadCatalogue);
                    var wet = plan.Submissions.Where(s => s.Level == 0).Select(s => (s.Feature, WaterRoadsDiagnostics.Wettest(s, width(s) / 2, result.Plan.Water, result.Plan.Terrain).Depth))
                        .Where(w => w.Depth >= 0.2).GroupBy(w => w.Feature, StringComparer.Ordinal).Select(g => (Feature: g.Key, Depth: g.Max(w => w.Depth))).OrderByDescending(w => w.Depth).ToList();
                    Console.WriteLine("ground roads with planned inland water >= 0.2 m over their outline: " + wet.Count
                        + (wet.Count > 0 ? " (" + string.Join("; ", wet.Take(Environment.GetEnvironmentVariable("WORLDENGINE_FORCED") == "1" ? 200 : 8).Select(w => w.Feature + " " + w.Depth.ToString("0.0", CultureInfo.InvariantCulture) + " m")) + ")" : string.Empty));
                }
                // Ticket-121: every road whose bridge or tunnel (or part of it) was left out, with why.
                var leftOut = report.Entries.Where(e => e.Reason.Contains("bridge was not built") || e.Reason.Contains("tunnel was not built")).ToList();
                Console.WriteLine("bridge/tunnel roads left out (in whole or part): " + leftOut.Count + "; bridges planned/left out " + plan.BridgesPlanned + "/" + plan.BridgesSkipped
                    + ", tunnels " + plan.TunnelsPlanned + "/" + plan.TunnelsSkipped);
                foreach (ReportEntry e in leftOut.OrderBy(e => e.Feature, StringComparer.Ordinal))
                    Console.WriteLine("  " + e.Outcome + " " + e.Feature + ": " + (e.Reason.Length > 260 ? e.Reason.Substring(0, 260) + "..." : e.Reason));
                Console.WriteLine();
            }
            if (reportTxt != null) GameReport(reportTxt);
            return 0;
        }

        private static void ShortDeadEndSummary(LayerReport report)
        {
            var reasons = report.Entries.SelectMany(e => e.Reason.Split(new[] { "; " }, StringSplitOptions.None)).ToArray();
            const string marker = " dead end piece is shorter than the game's minimum of ";
            var dropped = reasons.Where(r => r.Contains(marker)).Select(r =>
            {
                string[] parts = r.Split(new[] { marker, " for ", " (" }, StringSplitOptions.None);
                return (Length: double.Parse(parts[0].Substring(2).Replace(" m", ""), CultureInfo.InvariantCulture), Prefab: parts[2]);
            }).ToArray();
            Console.WriteLine("Skipped ways " + report.Entries.Count(e => e.Outcome == Outcome.Skipped && e.Count == 1)
                + " (all skipped source features including Detail exclusions " + report.Skipped + ")");
            Console.WriteLine("Short dead ends: narrowed " + reasons.Count(r => r.EndsWith("at its mapped length", StringComparison.Ordinal))
                + ", stretched " + reasons.Count(r => r.StartsWith("its dead end was lengthened by ", StringComparison.Ordinal)) + ", skipped " + dropped.Length);
            foreach (var group in dropped.GroupBy(d => d.Prefab).OrderBy(g => g.Key, StringComparer.Ordinal))
                Console.WriteLine("  short dead ends " + group.Key + ": " + string.Join(", ", group.GroupBy(d => Math.Min(20, 2 * (int)(d.Length / 2)))
                    .OrderBy(g => g.Key).Select(g => g.Key + "m=" + g.Count())));
        }

        /// <summary>
        /// Ticket-125: "shape-replay &lt;cache&gt; &lt;catalogue&gt;" plans Honolulu at 14336 m as the game runs did
        /// (Everything, Strong, sea level 511.7) from a download cache and prints the GameShape folds by class.
        /// </summary>
        public static async Task<int> ShapeReplay(string cache, string cataloguePath)
        {
            RoadCatalogue catalogue = RoadCatalogue.Load(cataloguePath);
            var request = new ImportRequest(21.304547, -157.855676, new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Roundabouts, Layer.OutsideConnections }, 14336d,
                surroundingsSizeMetres: 4 * 14336d, smoothing: Smoothing.Strong)
            {
                RoadCatalogue = catalogue, DetailLevel = DetailLevel.Everything, RoadRetryPause = TimeSpan.Zero, SeaLevelMetres = 511.7,
                RepairFolds = Environment.GetEnvironmentVariable("WORLDENGINE_NOREPAIR") != "1",
                LeaveOutServiceAlongside = Environment.GetEnvironmentVariable("WORLDENGINE_NOALONGSIDE") != "1"
            };
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var cleanup = new CleanupLine();
            ImportResult result = await ImportPlanner.PlanAsync(request, new RecordedSourceData(cache), cleanup, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("roads not planned");
            Console.WriteLine("honolulu 14336 m: " + plan.Submissions.Count + " pieces, planned in " + timer.Elapsed.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " s");
            if (cleanup.Line != null) Console.WriteLine(cleanup.Line);
            Console.WriteLine(GameShapeClasses(plan.Submissions, catalogue, result.Plan.Terrain));
            return 0;
        }

        /// <summary>Forced and skipped roads of an in-game Import report, by cause (what the game did with the plan).</summary>
        private static void GameReport(string path)
        {
            var lines = File.ReadAllLines(path).SkipWhile(l => !l.StartsWith("Roads:", StringComparison.Ordinal)).Skip(1).TakeWhile(l => l.StartsWith("  ", StringComparison.Ordinal)).ToList();
            Console.WriteLine("in-game report " + Path.GetFileName(path) + ": " + lines.Count + " road lines");
            foreach (string outcome in new[] { "Forced", "Skipped" })
            {
                var of = lines.Where(l => l.StartsWith("  " + outcome + " road ", StringComparison.Ordinal)).Select(l => l.Substring(l.IndexOf(':') < 0 ? 0 : l.IndexOf(':') + 1)).ToList();
                Console.WriteLine("  " + outcome + " " + of.Count + ":");
                foreach (var g in of.GroupBy(outcome == "Forced" ? ForcedCause : new Func<string, string>(r => Drivability.CausesOf(r).FirstOrDefault() ?? GameCause(r))).OrderByDescending(g => g.Count()).Take(12))
                    Console.WriteLine("    " + g.Count().ToString(CultureInfo.InvariantCulture).PadLeft(6) + "  " + g.Key);
            }
        }

        /// <summary>
        /// Ticket-125: GameShape folds of a plan by class (the classes of invalid-shape.md): fold in the edge
        /// itself (mid-edge), at a dead end, at a two-arm node, or at a junction by the piece's smallest arm
        /// angle there; and by level. Node offset 0.5 m (the game's for every road) where the catalogue has none.
        /// </summary>
        internal static string GameShapeClasses(IReadOnlyList<RoadSubmission> pieces, RoadCatalogue catalogue, TerrainPlan? terrain = null)
        {
            Func<double, double, double>? ground = terrain is null ? null : terrain.HeightAt;
            IReadOnlyList<GameShape.Fold> folds = GameShape.Predict(pieces, GameShape.Nets(catalogue, 0.5), null, ground);
            var at = new Dictionary<string, List<(RoadSubmission S, bool Start)>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in pieces)
                foreach (bool st in new[] { true, false })
                {
                    string id = st ? s.StartEndpoint : s.EndEndpoint;
                    if (!at.TryGetValue(id, out var l)) at.Add(id, l = new List<(RoadSubmission, bool)>());
                    l.Add((s, st));
                }
            (double X, double Z) Dir(RoadSubmission s, bool st)
            {
                RoadPoint o = st ? s.Start : s.End;
                foreach (RoadPoint p in st ? new[] { s.Control1, s.Control2, s.End } : new[] { s.Control2, s.Control1, s.Start })
                {
                    double d = Math.Sqrt((p.X - o.X) * (p.X - o.X) + (p.Z - o.Z) * (p.Z - o.Z));
                    if (d > 1e-6) return ((p.X - o.X) / d, (p.Z - o.Z) / d);
                }
                return (1, 0);
            }
            var classes = new Dictionary<string, int>(StringComparer.Ordinal);
            var waysByClass = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var levels = new Dictionary<string, int>(StringComparer.Ordinal);
            var detail = new Dictionary<string, int>(StringComparer.Ordinal);
            void Add(Dictionary<string, int> d, string k) => d[k] = (d.TryGetValue(k, out int n) ? n : 0) + 1;
            foreach (GameShape.Fold f in folds)
            {
                RoadSubmission s = f.Piece;
                Add(levels, s.Level > 0 ? "raised" : s.Level < 0 ? "lowered" : "ground");
                string cls;
                if (f.Node == null)
                {
                    cls = "mid-edge";
                    int a = at[s.StartEndpoint].Count, b = at[s.EndEndpoint].Count;
                    Add(detail, "mid-edge ends " + Math.Min(a, b) + "/" + Math.Max(a, b) + (ShapeModel.LengthOf(s) < 2 * (s.MinimumLengthMetres > 0 ? s.MinimumLengthMetres : 16) ? " short" : ""));
                }
                else
                {
                    bool st = f.Part == GameShape.Part.StartNode;
                    var arms = at[f.Node];
                    (double dx, double dz) = Dir(s, st);
                    double best = 180d;
                    RoadSubmission? with = null;
                    foreach ((RoadSubmission o, bool ost) in arms)
                    {
                        if (ReferenceEquals(o, s) && ost == st) continue;
                        (double ox, double oz) = Dir(o, ost);
                        double ang = Math.Acos(Math.Max(-1, Math.Min(1, dx * ox + dz * oz))) * 180d / Math.PI;
                        if (ang < best) { best = ang; with = o; }
                    }
                    if (arms.Count == 1) cls = "dead end";
                    else if (arms.Count == 2)
                    {
                        cls = "two-arm";
                        RoadSubmission o = with!;
                        Add(detail, "two-arm " + (o.SourceId == s.SourceId ? "same way" : o.Name == s.Name && s.Name.Length > 0 ? "same name" : "other road")
                            + (o.PrefabId == s.PrefabId ? ", same prefab" : ", prefab change") + (o.Level == s.Level ? "" : ", level change")
                            + (180d - best < 2d ? ", straight" : 180d - best < 20d ? ", kink<20" : ", kink>=20"));
                    }
                    else
                    {
                        cls = best < 30d ? "junction <30" : best < 60d ? "junction 30-60" : "junction >=60";
                        string far = st ? s.EndEndpoint : s.StartEndpoint;
                        int fd = at[far].Count;
                        double len = ShapeModel.LengthOf(s);
                        Add(detail, "arms " + (arms.Count >= 6 ? "6+" : arms.Count.ToString(CultureInfo.InvariantCulture)));
                        Add(detail, "smallest arm angle " + (best < 5d ? "<5" : best < 10d ? "5-10" : best < 20d ? "10-20" : best < 30d ? "20-30" : "30+"));
                        Add(detail, cls + ": far end " + (fd == 1 ? "dead end" : fd == 2 ? (at[far].Any(a => !ReferenceEquals(a.S, s) && a.S.PrefabId == s.PrefabId && a.S.Level == s.Level) ? "two-arm same prefab" : "two-arm other") : "junction")
                            + (len < 20 ? ", <20 m" : len < 40 ? ", 20-40 m" : len < 80 ? ", 40-80 m" : ", 80+ m") + (with!.Level != 0 || s.Level != 0 ? ", grade" : ""));
                    }
                }
                Add(classes, cls);
                if (!waysByClass.TryGetValue(cls, out var ways)) waysByClass.Add(cls, ways = new HashSet<string>(StringComparer.Ordinal));
                ways.Add(s.SourceId);
            }
            string Join(Dictionary<string, int> d) => string.Join(", ", d.OrderByDescending(p => p.Value).Select(p => p.Key + " " + p.Value));
            string text = "game-shape folds " + folds.Count + " (" + Join(classes) + "; " + Join(levels) + ")";
            text += "\nways with predicted folds " + folds.Select(f => f.Piece.SourceId).Distinct(StringComparer.Ordinal).Count()
                + " (" + Join(waysByClass.ToDictionary(p => p.Key, p => p.Value.Count, StringComparer.Ordinal)) + ")";
            if (Environment.GetEnvironmentVariable("WORLDENGINE_SHAPE") == "1") text += "\n  " + string.Join("\n  ", detail.OrderByDescending(p => p.Value).Select(p => p.Value.ToString(CultureInfo.InvariantCulture).PadLeft(5) + "  " + p.Key));
            // WORLDENGINE_SHAPE_SAMPLES=n: every n-th fold with its node's arms and the model's cuts.
            if (int.TryParse(Environment.GetEnvironmentVariable("WORLDENGINE_SHAPE_SAMPLES"), out int every) && every > 0)
                for (int i = 0; i < folds.Count; i += every)
                {
                    GameShape.Fold f = folds[i];
                    text += "\n  sample " + f.Piece.PieceId + " " + f.Part + " at " + f.X.ToString("0.0", CultureInfo.InvariantCulture) + "," + f.Z.ToString("0.0", CultureInfo.InvariantCulture);
                    foreach (string node in new[] { f.Piece.StartEndpoint, f.Piece.EndEndpoint })
                        foreach ((RoadSubmission o, bool ost) in at[node])
                        {
                            (double ox, double oz) = Dir(o, ost);
                            text += "\n    " + (node == f.Node ? "*" : " ") + node + ": " + o.PieceId + " " + o.PrefabId + " L" + o.Level + " len " + ShapeModel.LengthOf(o).ToString("0.0", CultureInfo.InvariantCulture)
                                + " dir " + (Math.Atan2(oz, ox) * 180d / Math.PI).ToString("0", CultureInfo.InvariantCulture) + " far " + (ost ? o.EndEndpoint : o.StartEndpoint) + "(" + at[ost ? o.EndEndpoint : o.StartEndpoint].Count + ")";
                        }
                    foreach (string l in GameShape.Describe(pieces, GameShape.Nets(catalogue, 0.5), f.Piece.PieceId).Take(1)) text += "\n    " + l;
                }
            return text;
        }

        /// <summary>
        /// Ticket-126: folds at junctions whose piece has another arm within 5 degrees, by where the two arms
        /// came from: one OSM node in the source (a mapped fork), or OSM nodes the clean-up merged.
        /// </summary>
        internal static string ParallelArms(IReadOnlyList<RoadSubmission> pieces, RoadCatalogue catalogue, Drivability.Net net)
        {
            IReadOnlyList<GameShape.Fold> folds = GameShape.Predict(pieces, GameShape.Nets(catalogue, 0.5));
            var at = new Dictionary<string, List<(RoadSubmission S, bool Start)>>(StringComparer.Ordinal);
            foreach (RoadSubmission s in pieces)
                foreach (bool st in new[] { true, false })
                {
                    string id = st ? s.StartEndpoint : s.EndEndpoint;
                    if (!at.TryGetValue(id, out var l)) at.Add(id, l = new List<(RoadSubmission, bool)>());
                    l.Add((s, st));
                }
            (double X, double Z) Dir(RoadSubmission s, bool st)
            {
                RoadPoint o = st ? s.Start : s.End;
                foreach (RoadPoint p in st ? new[] { s.Control1, s.Control2, s.End } : new[] { s.Control2, s.Control1, s.Start })
                {
                    double d = Math.Sqrt((p.X - o.X) * (p.X - o.X) + (p.Z - o.Z) * (p.Z - o.Z));
                    if (d > 1e-6) return ((p.X - o.X) / d, (p.Z - o.Z) / d);
                }
                return (1, 0);
            }
            var highway = net.OsmEdges.GroupBy(e => e.SourceId).ToDictionary(g => g.Key, g => g.First().Highway, StringComparer.Ordinal);
            var nodesOf = net.OsmEdges.GroupBy(e => e.SourceId).ToDictionary(g => g.Key, g => g.SelectMany(e => new[] { e.From, e.To }).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var lines = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var foldsWithPartner = new HashSet<string>(StringComparer.Ordinal);
            foreach (GameShape.Fold f in folds)
            {
                if (f.Node == null || at[f.Node].Count < 3) continue;
                RoadSubmission s = f.Piece;
                bool st = f.Part == GameShape.Part.StartNode;
                (double dx, double dz) = Dir(s, st);
                foreach ((RoadSubmission o, bool ost) in at[f.Node])
                {
                    if (ReferenceEquals(o, s) && ost == st) continue;
                    (double ox, double oz) = Dir(o, ost);
                    double ang = Math.Acos(Math.Max(-1, Math.Min(1, dx * ox + dz * oz))) * 180d / Math.PI;
                    if (ang >= 5d) continue;
                    foldsWithPartner.Add(s.PieceId + "|" + f.Part);
                    string key = string.CompareOrdinal(s.PieceId, o.PieceId) < 0 ? s.PieceId + "|" + o.PieceId : o.PieceId + "|" + s.PieceId;
                    if (!seen.Add(f.Node + key)) continue;
                    RoadPoint n = st ? s.Start : s.End;
                    double D(RoadPoint q) => Math.Sqrt((q.X - n.X) * (q.X - n.X) + (q.Z - n.Z) * (q.Z - n.Z));
                    nodesOf.TryGetValue(s.SourceId, out var ns); nodesOf.TryGetValue(o.SourceId, out var no);
                    bool shared = ns != null && no != null && ns.Intersect(no).Any(id => net.OsmNodes.TryGetValue(id, out RoadPoint q) && D(q) < 40);
                    string hs = highway.TryGetValue(s.SourceId, out string? h1) ? h1 : "?", ho = highway.TryGetValue(o.SourceId, out string? h2) ? h2 : "?";
                    string kinds = string.Join("+", new[] { hs, ho }.OrderBy(x => x, StringComparer.Ordinal));
                    string farS = st ? s.EndEndpoint : s.StartEndpoint, farO = ost ? o.EndEndpoint : o.StartEndpoint;
                    string origin = s.SourceId == o.SourceId ? "same way" : shared ? "mapped fork" : "merged nodes";
                    string cat = origin + (farS == farO ? ", same far node" : "") + ", arms " + (at[f.Node].Count >= 6 ? "6+" : at[f.Node].Count.ToString(CultureInfo.InvariantCulture));
                    counts[cat] = (counts.TryGetValue(cat, out int c1) ? c1 : 0) + 1;
                    string dead = "dead-end far ends " + ((at[farS].Count == 1 ? 1 : 0) + (at[farO].Count == 1 ? 1 : 0)) + " (" + kinds + ")";
                    counts[dead] = (counts.TryGetValue(dead, out int c3) ? c3 : 0) + 1;
                    {
                        Func<RoadSubmission, double> width = ShapeModel.Widths(catalogue);
                        RoadPoint[] Line(RoadSubmission x) => Enumerable.Range(0, 17).Select(i => { double t = i / 16d, u = 1 - t; return new RoadPoint(u * u * u * x.Start.X + 3 * u * u * t * x.Control1.X + 3 * u * t * t * x.Control2.X + t * t * t * x.End.X, u * u * u * x.Start.Z + 3 * u * u * t * x.Control1.Z + 3 * u * t * t * x.Control2.Z + t * t * t * x.End.Z); }).ToArray();
                        RoadPoint[] ls = Line(s), lo = Line(o);
                        double bound = (width(s) + width(o)) / 2 + 2;
                        double Dl(RoadPoint q, RoadPoint[] l) => l.Zip(l.Skip(1), (p1, p2) => { double ddx = p2.X - p1.X, ddz = p2.Z - p1.Z, l2 = ddx * ddx + ddz * ddz; double tt = l2 <= 0 ? 0 : Math.Max(0, Math.Min(1, ((q.X - p1.X) * ddx + (q.Z - p1.Z) * ddz) / l2)); double ex = p1.X + ddx * tt - q.X, ez = p1.Z + ddz * tt - q.Z; return Math.Sqrt(ex * ex + ez * ez); }).Min();
                        bool onS = ls.All(q => Dl(q, lo) <= bound), onO = lo.All(q => Dl(q, ls) <= bound);
                        string lying = "lying on the other: " + (onS || onO ? "yes" : "no") + " (" + dead + ")";
                        counts[lying] = (counts.TryGetValue(lying, out int c4) ? c4 : 0) + 1;
                    }
                    counts["kind " + kinds + " (" + origin + ")"] = (counts.TryGetValue("kind " + kinds + " (" + origin + ")", out int c2) ? c2 : 0) + 1;
                    if (lines.Count < 60)
                        lines.Add("  " + origin + " " + f.Node + " at " + n + ": " + s.PieceId + " (" + hs + ", " + ShapeModel.LengthOf(s).ToString("0", CultureInfo.InvariantCulture) + " m) / " + o.PieceId + " (" + ho + ", "
                            + ShapeModel.LengthOf(o).ToString("0", CultureInfo.InvariantCulture) + " m) " + ang.ToString("0.0", CultureInfo.InvariantCulture) + " deg, far " + farS + "(" + at[farS].Count + ") / " + farO + "(" + at[farO].Count + ")");
                }
            }
            return "parallel arm pairs at folding junctions " + seen.Count + " (folds with an arm within 5 deg: " + foldsWithPartner.Count + "):\n" + string.Join("\n", counts.OrderByDescending(p => p.Value).Select(p => p.Value.ToString(CultureInfo.InvariantCulture).PadLeft(6) + "  " + p.Key)) + "\n" + string.Join("\n", lines);
        }

        private static string GameCause(string r) => r.Contains("the game refused") ? "the game refused it" : r.Contains("left out") ? "left out (other)" : r.Trim().Length > 60 ? r.Trim().Substring(0, 60) : r.Trim();

        private static string ForcedCause(string r) =>
            r.Contains("folding back") ? "invalid shape (outline folds) forced" : r.Contains("clearance") ? "not enough clearance forced" : r.Contains("water") ? "in water forced"
            : r.Contains("steeper than the game") || r.Contains("20%") ? "steeper than 20% forced" : "other: " + (r.Length > 60 ? r.Substring(0, 60) : r);

        internal static async Task<(Drivability.Net, ImportResult, ImportRequest)> Plan(TestPlace place, ISourceData source, bool gameSettings = false,
            Action<TimeSpan>? planTime = null, DetailLevel detail = DetailLevel.Everything, Smoothing smoothing = Smoothing.Light)
        {
            // WORLDENGINE_CATALOGUE=file: plan with another road catalogue (e.g. a copy of the game's export).
            string? other = Environment.GetEnvironmentVariable("WORLDENGINE_CATALOGUE");
            RoadCatalogue catalogue = string.IsNullOrEmpty(other) ? RoadsLayerTests.FixtureCatalogue() : RoadCatalogue.Load(other);
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Roundabouts, Layer.OutsideConnections }, place.MapSizeMetres,
                surroundingsSizeMetres: gameSettings ? TestPlaces.SurroundingsSizeMetres(place) : 0, smoothing: gameSettings ? smoothing : Smoothing.Off)
            {
                RoadCatalogue = catalogue, DetailLevel = detail, RoadRetryPause = TimeSpan.Zero,
                // WORLDENGINE_NOREPAIR=1: plan without the ticket-125 fold repair (for before/after).
                RepairFolds = Environment.GetEnvironmentVariable("WORLDENGINE_NOREPAIR") != "1",
                // WORLDENGINE_NOALONGSIDE=1: plan without the ticket-126 rule (for before/after).
                LeaveOutServiceAlongside = Environment.GetEnvironmentVariable("WORLDENGINE_NOALONGSIDE") != "1"
            };
            var cleanup = new CleanupLine();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            if (Environment.GetEnvironmentVariable("WORLDENGINE_HIGHWAY_DIAGNOSE") == "1")
                request.Log = line => { if (line.StartsWith("highway overlap ", StringComparison.Ordinal) || line.Contains("bridges and tunnels")
                    || line.StartsWith("Highway fallback", StringComparison.Ordinal)) Console.WriteLine(line); };
            ImportResult result = await ImportPlanner.PlanAsync(request, source, cleanup, CancellationToken.None);
            planTime?.Invoke(timer.Elapsed);
            if (cleanup.Line != null) Console.WriteLine(cleanup.Line);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("roads not planned for " + place.Name + ": "
                + result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries.LastOrDefault()?.Reason);
            Drivability.Net net = Drivability.FromPlan(plan, result, catalogue);
            net.HalfSize = place.MapSizeMetres / 2d;
            return (net, result, request);
        }

        /// <summary>Keeps the Roads clean-up progress line (merges, pieces kept connected, largest end moves).</summary>
        private sealed class CleanupLine : IProgress<string>
        {
            public string? Line;
            public void Report(string value) { if (value.StartsWith("Roads: clean-up", StringComparison.Ordinal)) Line = value; if (value.StartsWith("Roads: shaped junctions", StringComparison.Ordinal)) Console.WriteLine(value); }
        }

        /// <summary>The recording, with one Overpass road answer from a file for any Overpass request it lacks.</summary>
        private sealed class WithOverpass : ISourceData
        {
            private readonly ISourceData _inner;
            private readonly string _file;
            public WithOverpass(ISourceData inner, string file) { _inner = inner; _file = file; }
            public async Task<SourceResponse> FetchAsync(Providers.Networking.DownloadRequestSpec request, CancellationToken token)
            {
                SourceResponse response = await _inner.FetchAsync(request, token).ConfigureAwait(false);
                if (response.Succeeded || request.Identity.StableResourceIdentity.IndexOf("overpass-bbox", StringComparison.Ordinal) < 0) return response;
                return SourceResponse.Content(() => File.OpenRead(_file));
            }
        }
    }
}
