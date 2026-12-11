using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Diagnostic (ticket-116): "water-roads &lt;cache folder&gt; &lt;road catalogue&gt; [report.txt]" plans
    /// Honolulu at 14336 m as the game run of 2026-11-14 did, from a download cache, and lists the
    /// ground roads whose outline lies in planned inland water, against the run's roads forced in water.
    /// </summary>
    internal static class WaterRoadsDiagnostics
    {
        public static async Task<int> Run(string cache, string cataloguePath, string? reportPath)
        {
            RoadCatalogue catalogue = RoadCatalogue.Load(cataloguePath);
            // WATER_CENTRE="lat,lon[,Light]" plans another place than Honolulu.
            string[]? centre = Environment.GetEnvironmentVariable("WATER_CENTRE")?.Split(',');
            double lat = centre != null ? double.Parse(centre[0], CultureInfo.InvariantCulture) : 21.304547, lon = centre != null ? double.Parse(centre[1], CultureInfo.InvariantCulture) : -157.855676;
            Smoothing smoothing = centre != null && centre.Length > 2 ? (Smoothing)Enum.Parse(typeof(Smoothing), centre[2]) : Smoothing.Strong;
            var request = new ImportRequest(lat, lon, new[] { Layer.Terrain, Layer.Water, Layer.Roads }, 14336d,
                surroundingsSizeMetres: 4 * 14336d, smoothing: smoothing)
            {
                RoadCatalogue = catalogue, DetailLevel = DetailLevel.Everything, RoadRetryPause = TimeSpan.Zero, SeaLevelMetres = 511.7,
                Log = l => Console.WriteLine("  " + l)
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, new RecordedSourceData(cache), null, CancellationToken.None);
            Console.WriteLine(string.Join("\n", result.Report.Layers.Select(l => l.Layer + ": " + l.Built + " built, " + l.Approximated + " approximated, " + l.Skipped + " skipped")));
            // Ticket-122: the channels narrowed beside a road.
            foreach (ReportEntry e in result.Report.Layers.Where(l => l.Layer == Layer.Water).SelectMany(l => l.Entries).Where(e => e.Reason.Contains("narrowed beside the road")))
                Console.WriteLine("  narrowed: " + e.Outcome + " " + e.Feature + ": " + e.Reason);
            foreach (ReportEntry e in result.Report.Layers.Where(l => l.Layer == Layer.Water).SelectMany(l => l.Entries).Where(e => e.Reason.Contains("mountain torrent")))
                Console.WriteLine("  torrent: " + e.Feature);
            foreach (WorldEngine.Core.Import.WaterBody b in result.Plan.Water!.Bodies.Where(b => b.Sources.Count > 0 && b.Course.Count > 1))
                Console.WriteLine("  watered: " + b.Feature + " (" + b.Sources.Count + " sources)");
            Console.WriteLine("ROADS CUT AT WATER: " + result.Report.Layers.Where(l => l.Layer == Layer.Roads).SelectMany(l => l.Entries).Count(e => e.Reason.Contains("crosses water and is not marked as a bridge"))
                + ", unmapped crossings built as bridges " + result.Report.Layers.Where(l => l.Layer == Layer.Roads).SelectMany(l => l.Entries).Count(e => e.Reason.Contains("without a mapped bridge: built as a bridge")));
            // Ticket-123: culverts carried on, creeks left dry for want of an outlet.
            foreach (ReportEntry e in result.Report.Layers.Where(l => l.Layer == Layer.Water).SelectMany(l => l.Entries).Where(e => e.Feature == "Culverts" || e.Reason.Contains("where its water could leave")))
                Console.WriteLine("  WATER123: " + e.Outcome + " " + e.Feature + " (" + e.Count + "): " + e.Reason.Substring(0, Math.Min(60, e.Reason.Length)));
            HashSet<string> forced = new HashSet<string>(StringComparer.Ordinal);
            if (reportPath != null)
                foreach (string line in File.ReadLines(reportPath))
                {
                    Match m = Regex.Match(line, @"^\s+Forced road (osm:way:\d+)");
                    if (m.Success && line.Contains("spreads past the planned shore")) forced.Add(m.Groups[1].Value);
                }
            string? ids = Environment.GetEnvironmentVariable("WATER_IDS");
            if (ids != null) Dump(result, ids.Split(','));
            string? at = Environment.GetEnvironmentVariable("WATER_AT");
            if (at != null)
            {
                string[] xz = at.Split(',');
                double ax = double.Parse(xz[0], CultureInfo.InvariantCulture), az = double.Parse(xz[1], CultureInfo.InvariantCulture), reach = xz.Length > 2 ? double.Parse(xz[2], CultureInfo.InvariantCulture) : 150;
                bool Near(RoadPoint p) => (p.X - ax) * (p.X - ax) + (p.Z - az) * (p.Z - az) < reach * reach;
                Dump(result, result.Plan.Roads!.Submissions.Where(s => Near(s.Start) || Near(s.End) || Near(At(s, 0.5))).Select(s => s.SourceId).Distinct().ToArray(), ax, az, reach);
                WaterPlan w = result.Plan.Water!; TerrainPlan t = result.Plan.Terrain!;
                for (double z = az + reach; z >= az - reach; z -= 7)
                {
                    var sb = new System.Text.StringBuilder();
                    for (double x = ax - reach; x <= ax + reach; x += 7)
                    {
                        double s = w.SeedSurfaceAt(x, z), g = t.HeightAt(x, z);
                        sb.Append(double.IsNaN(s) ? (w.DistanceToDryChannel(x, z, 3) < 4 ? "  ~~" : "    ") : ((s - g) >= 0 ? " " : "-") + Math.Min(9.9, Math.Abs(s - g)).ToString("0.0", CultureInfo.InvariantCulture));
                    }
                    Console.WriteLine("GRIDW " + z.ToString("0") + sb);
                }
                for (double z = az + reach; z >= az - reach; z -= 7)
                {
                    var sb = new System.Text.StringBuilder();
                    for (double x = ax - reach; x <= ax + reach; x += 7) sb.Append(t.HeightAt(x, z).ToString("0", CultureInfo.InvariantCulture).PadLeft(4));
                    Console.WriteLine("GRIDH " + z.ToString("0") + sb);
                }
                WaterSpreadResult spread = WaterSpread.Predict(w, t.HeightAt, result.Plan.Roads!.Submissions, ShapeModel.Widths(catalogue), 1.5);
                for (double z = az + reach; z >= az - reach; z -= 7)
                {
                    var sb = new System.Text.StringBuilder();
                    for (double x = ax - reach; x <= ax + reach; x += 7)
                    {
                        double s = spread.SurfaceAt(x, z), g = spread.GroundAt(x, z);
                        sb.Append(" " + g.ToString("0.0", CultureInfo.InvariantCulture) + (double.IsNaN(s) ? "      " : "/" + s.ToString("0.0", CultureInfo.InvariantCulture).PadLeft(5)));
                    }
                    Console.WriteLine("GRIDS " + z.ToString("0") + sb);
                }
            }
            Report(result, catalogue, forced);
            // The terrain before the Roads Layer lowered the cuttings.
            var before = new ImportRequest(lat, lon, new[] { Layer.Terrain, Layer.Water }, 14336d, surroundingsSizeMetres: 4 * 14336d, smoothing: smoothing) { SeaLevelMetres = 511.7 };
            TerrainPlan unrouted = (await ImportPlanner.PlanAsync(before, new RecordedSourceData(cache), null, CancellationToken.None)).Plan.Terrain!;
            Func<RoadSubmission, double> width = ShapeModel.Widths(catalogue);
            int wetAfter = 0, wetBefore = 0;
            foreach (RoadSubmission s in result.Plan.Roads!.Submissions)
            {
                if (s.Level != 0) continue;
                double a = Wettest(s, width(s) / 2, result.Plan.Water!, result.Plan.Terrain!).Depth, b = Wettest(s, width(s) / 2, result.Plan.Water!, unrouted).Depth;
                if (a >= 0.2) wetAfter++;
                if (b >= 0.2) wetBefore++;
                if (a >= 0.2 && b < 0.2) Console.WriteLine("  wet only after the cuttings: " + s.Feature + " " + a.ToString("0.0", CultureInfo.InvariantCulture) + " m");
            }
            Console.WriteLine("wet ground pieces on the final terrain " + wetAfter + ", on the terrain before the cuttings " + wetBefore);
            foreach ((string name, TerrainPlan t) in new[] { ("final terrain", result.Plan.Terrain!), ("terrain before the cuttings", unrouted) })
            {
                float[] spill = Spill(result.Plan.Water!, t);
                int cells = spill.Count(v => !float.IsNaN(v));
                Console.WriteLine("spill on the " + name + ": " + cells + " dry cells under a planned water surface they connect to");
                {
                    WaterPlan w = result.Plan.Water!;
                    double cs = w.CellSizeMetres, hh = w.MapSizeMetres / 2;
                    var touched = new HashSet<string>(StringComparer.Ordinal);
                    foreach (RoadSubmission s in result.Plan.Roads!.Submissions)
                    {
                        if (s.Level != 0) continue;
                        double len = ShapeModel.LengthOf(s); int m = Math.Max(4, (int)Math.Ceiling(len / 2));
                        for (int i = 0; i <= m; i++)
                        {
                            RoadPoint p = At(s, i / (double)m);
                            int col = (int)Math.Floor((p.X + hh) / cs), row = (int)Math.Floor((hh - p.Z) / cs);
                            if (col < 0 || row < 0 || col >= w.Resolution || row >= w.Resolution) continue;
                            float v = spill[row * w.Resolution + col];
                            if (!float.IsNaN(v) && v - t.HeightAt(p.X, p.Z) >= 0.2) { touched.Add(s.SourceId); break; }
                        }
                    }
                    Console.WriteLine("  ground roads over spill cells: " + touched.Count + " (forced in the game: " + touched.Count(forced.Contains) + ")");
                }
                if (t == result.Plan.Terrain)
                {
                    WaterPlan w = result.Plan.Water!;
                    double cell = w.CellSizeMetres, half = w.MapSizeMetres / 2;
                    var sample = new List<string>();
                    for (int c = 0; c < spill.Length && sample.Count < 25; c += 1)
                        if (!float.IsNaN(spill[c]) && (c % 7 == 0)) sample.Add(((c % w.Resolution + 0.5) * cell - half).ToString("0") + "," + (half - (c / w.Resolution + 0.5) * cell).ToString("0") + " " + (spill[c] - t.HeightAt((c % w.Resolution + 0.5) * cell - half, half - (c / w.Resolution + 0.5) * cell)).ToString("0.0") + " m");
                    Console.WriteLine("  e.g. " + string.Join("; ", sample));
                }
            }
            return 0;
        }

        private static void Dump(ImportResult result, string[] ids, double ax = double.NaN, double az = 0, double reach = 0)
        {
            WaterPlan w = result.Plan.Water!; TerrainPlan t = result.Plan.Terrain!;
            string F(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
            if (!double.IsNaN(ax))
            {
                foreach (RoadSubmission s in result.Plan.Roads!.Submissions.Where(s => ids.Contains(s.SourceId)))
                {
                    RoadPoint m = At(s, 0.5);
                    if ((m.X - ax) * (m.X - ax) + (m.Z - az) * (m.Z - az) > reach * reach * 2) continue;
                    Console.WriteLine("PIECE " + s.Feature + " L" + s.Level + " " + s.Start + " -> " + s.End + " ground " + F(t.HeightAt(s.Start.X, s.Start.Z)) + "/" + F(t.HeightAt(m.X, m.Z)) + "/" + F(t.HeightAt(s.End.X, s.End.Z)) + " elev " + F(s.StartElevationMetres) + "/" + F(s.EndElevationMetres));
                }
                foreach (WaterBody b in w.Bodies.Where(b => b.Course.Count > 1))
                    for (int i = 0; i < b.Course.Count; i++)
                    {
                        CoursePoint c = b.Course[i];
                        double d = Math.Sqrt((c.X - ax) * (c.X - ax) + (c.Z - az) * (c.Z - az));
                        if (d < reach * 1.5) Console.WriteLine("   course " + b.Feature + " #" + i + "/" + b.Course.Count + " at " + F(c.X) + "," + F(c.Z) + " surface " + F(c.SurfaceMetres) + " ground " + F(t.HeightAt(c.X, c.Z)));
                    }
                foreach (WaterBody b in w.Bodies)
                    foreach (WaterSource src in b.Sources)
                    {
                        double d = Math.Sqrt((src.X - ax) * (src.X - ax) + (src.Z - az) * (src.Z - az));
                        if (d < 800) Console.WriteLine("   source " + b.Feature + " at " + F(src.X) + "," + F(src.Z) + " d " + F(d) + " surface " + F(src.SurfaceMetres) + " bed " + F(src.BedMetres) + " r " + F(src.RadiusMetres));
                    }
                return;
            }
            foreach (RoadSubmission s in result.Plan.Roads!.Submissions.Where(s => ids.Contains(s.SourceId)))
            {
                RoadPoint m = At(s, 0.5);
                Console.WriteLine("DUMP " + s.Feature + " " + s.PieceId + " L" + s.Level + " " + s.Start + " -> " + s.End + " ground " + F(t.HeightAt(s.Start.X, s.Start.Z)) + "/" + F(t.HeightAt(m.X, m.Z)) + "/" + F(t.HeightAt(s.End.X, s.End.Z)) + " ends " + s.StartEndpoint + " " + s.EndEndpoint);
                foreach (WaterBody b in w.Bodies.Where(b => b.Course.Count > 1))
                {
                    for (int i = 0; i < b.Course.Count; i++)
                    {
                        CoursePoint c = b.Course[i];
                        double d = Math.Sqrt((c.X - m.X) * (c.X - m.X) + (c.Z - m.Z) * (c.Z - m.Z));
                        if (d < 80 || ((i == 0 || i == b.Course.Count - 1) && d < 200))
                            Console.WriteLine("   course " + b.Feature + " #" + i + "/" + b.Course.Count + " at " + F(c.X) + "," + F(c.Z) + " d " + F(d) + " surface " + F(c.SurfaceMetres) + " ground " + F(t.HeightAt(c.X, c.Z)));
                    }
                    foreach (WaterSource src in b.Sources)
                    {
                        double d = Math.Sqrt((src.X - m.X) * (src.X - m.X) + (src.Z - m.Z) * (src.Z - m.Z));
                        if (d < 700) Console.WriteLine("   source " + b.Feature + " d " + F(d) + " surface " + F(src.SurfaceMetres) + " bed " + F(src.BedMetres));
                    }
                }
            }
        }

        internal static void Report(ImportResult result, RoadCatalogue catalogue, HashSet<string> forced)
        {
            WaterPlan water = result.Plan.Water!;
            TerrainPlan terrain = result.Plan.Terrain!;
            RoadsPlan roads = result.Plan.Roads!;
            Func<RoadSubmission, double> width = ShapeModel.Widths(catalogue);
            // Ticket-123: river and creek runs that end on land (not at the sea, a lake, another run or the map edge).
            {
                var runs = water.Bodies.Where(b => b.Course.Count > 1).ToList();
                double edge = water.MapSizeMetres / 2 - 60;
                int deadEnds = 0;
                foreach (WaterBody b in runs)
                    foreach (CoursePoint e in new[] { b.Course[0], b.Course[b.Course.Count - 1] })
                    {
                        if (Math.Abs(e.X) > edge || Math.Abs(e.Z) > edge) continue;
                        bool open = false;
                        for (int a = 0; a < 16 && !open; a++)
                            for (double r = 0; r <= 40 && !open; r += 10)
                                if (water.IsSeaAt(e.X + r * Math.Cos(a * Math.PI / 8), e.Z + r * Math.Sin(a * Math.PI / 8))) open = true;
                        if (!open) open = runs.Any(o => o != b && o.Course.Any(c => (c.X - e.X) * (c.X - e.X) + (c.Z - e.Z) * (c.Z - e.Z) < 40 * 40));
                        if (!open) open = water.Bodies.Any(o => o.Kind == WaterBodyKind.Lake && o.CheckPoints.Any(c => (c.X - e.X) * (c.X - e.X) + (c.Z - e.Z) * (c.Z - e.Z) < 60 * 60));
                        if (open) continue;
                        deadEnds++;
                        Console.WriteLine("  dead end: " + b.Feature + " at " + e.X.ToString("0", CultureInfo.InvariantCulture) + "," + e.Z.ToString("0", CultureInfo.InvariantCulture)
                            + " surface " + e.SurfaceMetres.ToString("0.0", CultureInfo.InvariantCulture) + (e.Equals(b.Course[0]) ? " (upstream end)" : " (downstream end)"));
                    }
                Console.WriteLine("DEAD ENDS: " + deadEnds);
            }
            var wet = new Dictionary<string, (int Pieces, double Worst, double X, double Z, string Kind)>(StringComparer.Ordinal);
            foreach (RoadSubmission s in roads.Submissions)
            {
                if (s.Level != 0) continue;
                (double depth, double x, double z, string kind) = Wettest(s, width(s) / 2, water, terrain);
                if (depth < 0.2) continue;
                wet.TryGetValue(s.SourceId, out var w);
                wet[s.SourceId] = (w.Pieces + 1, Math.Max(w.Worst, depth), depth > w.Worst ? x : w.X, depth > w.Worst ? z : w.Z, depth > w.Worst ? kind : w.Kind);
            }
            // Per wet piece: how much of its centre line is in planned water, does it end at a water cut.
            int centreShort = 0, centreLong = 0, edgeOnly = 0, atCut = 0, edgeOnlyAtCut = 0;
            foreach (RoadSubmission s in roads.Submissions)
            {
                if (s.Level != 0) continue;
                if (Wettest(s, width(s) / 2, water, terrain).Depth < 0.2) continue;
                double length = ShapeModel.LengthOf(s); int n = Math.Max(4, (int)Math.Ceiling(length / 2)); int wetCentre = 0;
                for (int i = 0; i <= n; i++) { RoadPoint p = At(s, i / (double)n); if (!water.IsSeaAt(p.X, p.Z) && water.SeedDepthAt(p.X, p.Z) > 0) wetCentre++; }
                bool cut = s.StartEndpoint.StartsWith("water-cut:", StringComparison.Ordinal) || s.EndEndpoint.StartsWith("water-cut:", StringComparison.Ordinal);
                if (cut) atCut++;
                if (wetCentre == 0) { edgeOnly++; if (cut) edgeOnlyAtCut++; }
                else if (wetCentre * length / n < 16) centreShort++; else centreLong++;
            }
            // Ground pieces whose centre line crosses a river, creek or canal course: the road dams it.
            var courses = water.Bodies.Where(b => b.Course.Count > 1).ToList();
            int dams = 0;
            foreach (RoadSubmission s in roads.Submissions)
            {
                if (s.Level != 0) continue;
                for (int k = 0; k < 16; k++)
                {
                    RoadPoint a = At(s, k / 16d), b = At(s, (k + 1) / 16d);
                    WaterBody? hit = courses.FirstOrDefault(body => Enumerable.Range(0, body.Course.Count - 1).Any(i => Crosses(a, b, body.Course[i], body.Course[i + 1])));
                    if (hit == null) continue;
                    dams++;
                    if (dams <= 40) Console.WriteLine("  dam: " + s.Feature + " " + s.PieceId + " over " + hit.Feature + " at " + a + (forced.Contains(s.SourceId) ? " FORCED" : ""));
                    break;
                }
            }
            Console.WriteLine("ground pieces crossing a river, creek or canal course: " + dams);
            var byKind = new Dictionary<string, int>();
            foreach (RoadSubmission s in roads.Submissions)
            {
                if (s.Level != 0) continue;
                var w = Wettest(s, width(s) / 2, water, terrain);
                if (w.Depth < 0.2) continue;
                string kind = "lake or other";
                double best = 60 * 60;
                foreach (WaterBody body in courses)
                    foreach (CoursePoint c in body.Course)
                    {
                        double d = (c.X - w.X) * (c.X - w.X) + (c.Z - w.Z) * (c.Z - w.Z);
                        if (d < best) { best = d; kind = body.Feature.StartsWith("Stream", StringComparison.Ordinal) ? "creek" : body.Kind.ToString(); }
                    }
                byKind[kind] = byKind.TryGetValue(kind, out int k) ? k + 1 : 1;
            }
            Console.WriteLine("wet pieces by water: " + string.Join(", ", byKind.Select(p => p.Key + " " + p.Value)));
            Console.WriteLine("wet pieces: centre dry, edge wet " + edgeOnly + " (" + edgeOnlyAtCut + " at a water cut); centre wet < 16 m " + centreShort + "; centre wet >= 16 m " + centreLong + "; ending at a water cut " + atCut);
            int both = wet.Keys.Count(forced.Contains);
            Console.WriteLine("ground roads with planned inland water >= 0.2 m over their outline: " + wet.Count + " (forced in water in the game: " + forced.Count + ", both: " + both + ")");
            foreach (var p in wet.OrderByDescending(p => p.Value.Worst).Take(60))
                Console.WriteLine("  " + p.Key + (forced.Contains(p.Key) ? " FORCED" : "") + " " + p.Value.Pieces + " pieces, " + p.Value.Worst.ToString("0.00", CultureInfo.InvariantCulture)
                    + " m at " + p.Value.X.ToString("0", CultureInfo.InvariantCulture) + "," + p.Value.Z.ToString("0", CultureInfo.InvariantCulture) + " " + p.Value.Kind
                    + " | " + string.Join("; ", result.Report.Layers.Where(l => l.Layer == Layer.Roads).SelectMany(l => l.Entries).Where(e => e.Feature.Contains(p.Key + " ")).Select(e => e.Reason.Length > 160 ? e.Reason.Substring(0, 160) : e.Reason)));
            // Ticket-123: the game's spreading water, predicted.
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                WaterSpreadResult spread = WaterSpread.Predict(water, terrain.HeightAt, roads.Submissions, width, double.Parse(Environment.GetEnvironmentVariable("WATER_SEA") ?? "2", CultureInfo.InvariantCulture));
                Console.WriteLine("PREDICTED by cause: " + string.Join(", ", spread.Flooded.GroupBy(p => p.Value.Cause).Select(g => g.Key + " " + g.Count() + " (" + g.Count(p => forced.Contains(p.Key)) + " forced)")));
                int hit = spread.Flooded.Keys.Count(forced.Contains);
                Console.WriteLine("PREDICTED: roads in the game's spreading water " + spread.Flooded.Count + " (" + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)
                    + " s); of the " + forced.Count + " forced in water in the game " + hit + " predicted, " + (forced.Count - hit) + " missed; " + (spread.Flooded.Count - hit) + " predicted but not forced");
                foreach (string f in forced.Where(f => !spread.Flooded.ContainsKey(f)).OrderBy(f => f))
                {
                    RoadSubmission[] pieces = roads.Submissions.Where(s => s.SourceId == f).ToArray();
                    string where = pieces.Length == 0 ? "no pieces" : pieces[0].Feature + " L" + string.Join("/", pieces.Select(s => s.Level).Distinct()) + " at " + pieces[0].Start
                        + " ground " + terrain.HeightAt(pieces[0].Start.X, pieces[0].Start.Z).ToString("0.0", CultureInfo.InvariantCulture)
                        + (pieces.Any(s => NearSea(water, s)) ? " NEAR SEA" : "");
                    Console.WriteLine("  missed: " + f + " " + where);
                }
                foreach (var p in spread.Flooded.Where(p => !forced.Contains(p.Key)).OrderByDescending(p => p.Value.Depth).Take(40))
                    Console.WriteLine("  predicted, not forced: " + p.Key + " " + p.Value.Depth.ToString("0.00", CultureInfo.InvariantCulture) + " m at " + p.Value.At + " L" + p.Value.Level + " elevation " + p.Value.Elevation.ToString("0.0", CultureInfo.InvariantCulture) + " " + p.Value.Cause + " " + roads.Submissions.First(s => s.SourceId == p.Key).Feature);
            }
            int within8 = 0, within20 = 0, further = 0;
            foreach (string f in forced.Where(f => !wet.ContainsKey(f)))
            {
                RoadSubmission[] pieces = roads.Submissions.Where(s => s.SourceId == f).ToArray();
                double nearest = double.PositiveInfinity; string near = "";
                foreach (RoadSubmission s in pieces)
                    for (int k = 0; k <= 16; k++)
                    {
                        RoadPoint p = At(s, k / 16d);
                        for (int r = 0; r <= 40; r += 2)
                            for (int a = 0; a < 16; a++)
                            {
                                double x = p.X + r * Math.Cos(a * Math.PI / 8), z = p.Z + r * Math.Sin(a * Math.PI / 8);
                                if (water.SeedDepthAt(x, z) > 0 && r < nearest)
                                {
                                    nearest = r;
                                    near = "surface " + water.SeedSurfaceAt(x, z).ToString("0.0", CultureInfo.InvariantCulture) + " road ground " + terrain.HeightAt(p.X, p.Z).ToString("0.0", CultureInfo.InvariantCulture) + " level " + s.Level + " at " + p;
                                }
                            }
                    }
                if (nearest <= 8) within8++; else if (nearest <= 20) within20++; else further++;
                Console.WriteLine("  forced, not wet in plan: " + f + " " + pieces.Length + " pieces; nearest planned water " + nearest + " m from the centre line; " + near);
            }
            Console.WriteLine("forced in the game, dry in the plan: nearest planned inland water within 8 m " + within8 + ", 8-20 m " + within20 + ", further " + further);
        }

        /// <summary>
        /// Floods from every planned inland water cell over 7 m cells whose ground (cell centre) lies
        /// under the surface it is reached from: the planned surface reaching cells that are not planned
        /// water. Returns that surface per cell, NaN elsewhere (planned water cells included).
        /// </summary>
        internal static float[] Spill(WaterPlan water, TerrainPlan terrain)
        {
            int n = water.Resolution;
            double cell = water.CellSizeMetres, half = water.MapSizeMetres / 2;
            var level = new float[n * n];
            var planned = new bool[n * n];
            var queue = new Queue<int>();
            var steps = new int[n * n];
            for (int c = 0; c < level.Length; c++)
            {
                level[c] = float.NaN;
                double x = (c % n + 0.5) * cell - half, z = half - (c / n + 0.5) * cell;
                double s = water.SeedSurfaceAt(x, z);
                if (double.IsNaN(s) || water.IsSea(c / n, c % n)) continue;
                planned[c] = true;
                level[c] = (float)s;
                queue.Enqueue(c);
            }
            while (queue.Count > 0)
            {
                int c = queue.Dequeue();
                int r = c / n, col = c % n;
                if (steps[c] >= 3) continue;
                foreach (int next in new[] { r > 0 ? c - n : -1, r < n - 1 ? c + n : -1, col > 0 ? c - 1 : -1, col < n - 1 ? c + 1 : -1 })
                {
                    if (next < 0 || planned[next] || water.IsSea(next / n, next % n)) continue;
                    double x = (next % n + 0.5) * cell - half, z = half - (next / n + 0.5) * cell;
                    double ground = terrain.HeightAt(x, z);
                    if (!(ground < level[c] - 0.2)) continue;
                    if (!float.IsNaN(level[next]) && level[next] >= level[c]) continue;
                    level[next] = level[c];
                    steps[next] = steps[c] + 1;
                    queue.Enqueue(next);
                }
            }
            for (int c = 0; c < level.Length; c++) if (planned[c]) level[c] = float.NaN;
            return level;
        }

        private static bool NearSea(WaterPlan water, RoadSubmission s)
        {
            for (int k = 0; k <= 8; k++)
            {
                RoadPoint p = At(s, k / 8d);
                for (int a = 0; a < 8; a++)
                    if (water.IsSeaAt(p.X + 30 * Math.Cos(a * Math.PI / 4), p.Z + 30 * Math.Sin(a * Math.PI / 4))) return true;
            }
            return false;
        }

        internal static bool Crosses(RoadPoint a, RoadPoint b, CoursePoint c, CoursePoint d)
        {
            double d1 = Cross(c.X - a.X, c.Z - a.Z, b.X - a.X, b.Z - a.Z), d2 = Cross(d.X - a.X, d.Z - a.Z, b.X - a.X, b.Z - a.Z);
            double d3 = Cross(a.X - c.X, a.Z - c.Z, d.X - c.X, d.Z - c.Z), d4 = Cross(b.X - c.X, b.Z - c.Z, d.X - c.X, d.Z - c.Z);
            return d1 * d2 < 0 && d3 * d4 < 0;
        }

        private static double Cross(double ax, double az, double bx, double bz) => ax * bz - az * bx;

        internal static RoadPoint At(RoadSubmission s, double t)
        {
            double u = 1 - t, a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
            return new RoadPoint(a * s.Start.X + b * s.Control1.X + c * s.Control2.X + d * s.End.X, a * s.Start.Z + b * s.Control1.Z + c * s.Control2.Z + d * s.End.Z);
        }

        /// <summary>The deepest planned inland water over a ground road's centre line or edges (water surface minus the road's ground).</summary>
        internal static (double Depth, double X, double Z, string Kind) Wettest(RoadSubmission s, double halfWidth, WaterPlan water, TerrainPlan terrain)
        {
            double length = ShapeModel.LengthOf(s);
            int n = Math.Max(4, (int)Math.Ceiling(length / 2));
            double best = 0, bx = 0, bz = 0; string kind = "";
            for (int i = 0; i <= n; i++)
            {
                double t = i / (double)n;
                RoadPoint p = At(s, t), a = At(s, Math.Max(0, t - 0.01)), b = At(s, Math.Min(1, t + 0.01));
                double dx = b.X - a.X, dz = b.Z - a.Z, l = Math.Sqrt(dx * dx + dz * dz);
                double nx = l > 0 ? -dz / l : 0, nz = l > 0 ? dx / l : 0;
                double road = terrain.HeightAt(p.X, p.Z);
                foreach (double o in new[] { 0, halfWidth, -halfWidth })
                {
                    double x = p.X + nx * o, z = p.Z + nz * o;
                    if (water.IsSeaAt(x, z)) continue;
                    double surface = water.SeedSurfaceAt(x, z);
                    if (double.IsNaN(surface)) continue;
                    double depth = surface - Math.Min(road, terrain.HeightAt(x, z));
                    if (depth > best) { best = depth; bx = x; bz = z; kind = o == 0 ? "centre" : "edge"; }
                }
            }
            return (best, bx, bz, kind);
        }
    }
}
