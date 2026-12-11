using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Diagnostic: "plan-dump &lt;place&gt; &lt;folder&gt;" plans a recorded place's roads at Everything
    /// and writes every road piece (pieces.tsv) and every report entry (report.tsv) for offline study.
    /// </summary>
    internal static class PlanDump
    {
        /// <summary>
        /// Diagnostic: "plan-cache &lt;latitude&gt; &lt;longitude&gt; &lt;download cache folder&gt;" plans a place
        /// the game has generated on this machine (Streets, every road Layer's inputs, 14336 m) from the
        /// mod's download cache, prints the planner's timing lines and a fingerprint of the road plan.
        /// For studying where planning time goes on a large city, and that a change keeps the plan.
        /// </summary>
        public static async Task<int> RunCache(string latitude, string longitude, string cache)
        {
            var request = new ImportRequest(double.Parse(latitude, CultureInfo.InvariantCulture), double.Parse(longitude, CultureInfo.InvariantCulture),
                new[] { Layer.Terrain, Layer.Water, Layer.Roads }, 14336d, double.Parse(Environment.GetEnvironmentVariable("WORLDENGINE_SCALE") ?? "1", CultureInfo.InvariantCulture))
            {
                RoadCatalogue = RoadsLayerTests.FixtureCatalogue(),
                RoadRetryPause = TimeSpan.Zero,
                Log = line => { if (line.StartsWith("plan ", StringComparison.Ordinal)) Console.WriteLine(line); }
            };
            if (Environment.GetEnvironmentVariable("WORLDENGINE_GREP") != null) request.DetailLevel = DetailLevel.Everything;
            // WORLDENGINE_PARKING: the parking lot trial as parking=all plans it, with its notes printed (2026-12-06, drawn aisles).
            bool parkingTrial = Environment.GetEnvironmentVariable("WORLDENGINE_PARKING") != null;
            if (parkingTrial) { ParkingAreas.Enabled = true; ParkingAreas.BuildAll = true; request.DetailLevel = DetailLevel.Everything; }
            var timer = System.Diagnostics.Stopwatch.StartNew();
            ImportResult result = await ImportPlanner.PlanAsync(request, new RecordedSourceData(cache, Environment.GetEnvironmentVariable("WORLDENGINE_PARKING") != null), null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("roads not planned");
            if (parkingTrial)
            {
                foreach (string note in result.Report.Layers.Single(l => l.Layer == Layer.Roads).Notes.Where(n => n.StartsWith("Parking", StringComparison.Ordinal))) Console.WriteLine(note);
                if (Environment.GetEnvironmentVariable("WORLDENGINE_PARKING") is string folder && System.IO.Directory.Exists(folder) && ParkingAreas.Latest != null)
                {
                    string G(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
                    var lots = new StringBuilder();
                    foreach (ParkingArea a in ParkingAreas.Latest.Areas)
                        lots.Append(a.WayId).Append('\t').Append(a.DrawnAisles ? "drawn" : a.Layout.Aisles.Any(x => x.Mapped) ? "mapped" : "none").Append('\t').Append(a.Layout.Stalls.Count).Append('\t')
                            .Append(string.Join(" ", a.Layout.Outline.Select(q => G(q.X) + "," + G(q.Z)))).Append('\t')
                            .Append(string.Join(" ", a.Layout.Stalls.Select(q => G(q.Centre.X) + "," + G(q.Centre.Z) + "," + q.HeadingX.ToString("0.#####", CultureInfo.InvariantCulture) + "," + q.HeadingZ.ToString("0.#####", CultureInfo.InvariantCulture)))).Append('\n');
                    System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "lots.tsv"), lots.ToString());
                    var roadsOut = new StringBuilder();
                    foreach (RoadSubmission r in plan.Submissions)
                        roadsOut.Append(r.PieceId).Append('\t').Append(r.PrefabId).Append('\t').Append(r.Level).Append('\t').Append(G(r.Start.X)).Append(',').Append(G(r.Start.Z)).Append(' ')
                            .Append(G(r.Control1.X)).Append(',').Append(G(r.Control1.Z)).Append(' ').Append(G(r.Control2.X)).Append(',').Append(G(r.Control2.Z)).Append(' ').Append(G(r.End.X)).Append(',').Append(G(r.End.Z)).Append('\n');
                    System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "roads.tsv"), roadsOut.ToString());
                }
            }
            // WORLDENGINE_GREP: also print the road report entries holding this text (2026-12-04, hairpins).
            if (Environment.GetEnvironmentVariable("WORLDENGINE_GREP") is string grep && grep.Length != 0)
                foreach (ReportEntry e in result.Report.Layers.Single(l => l.Layer == Layer.Roads).Entries)
                    if ((e.Feature + " " + e.Reason).IndexOf(grep, StringComparison.OrdinalIgnoreCase) >= 0) Console.WriteLine(e.Outcome + " " + e.Feature + ": " + e.Reason);
            string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
            var sb = new StringBuilder();
            foreach (RoadSubmission s in plan.Submissions)
                sb.Append(string.Join("|", s.PieceId, s.Level.ToString(CultureInfo.InvariantCulture), s.PrefabId, F(s.Start.X), F(s.Start.Z), F(s.End.X), F(s.End.Z),
                    F(s.StartElevationMetres), F(s.EndElevationMetres), F(s.StartHeightMetres), F(s.EndHeightMetres))).Append('\n');
            using (var sha = System.Security.Cryptography.SHA256.Create())
                Console.WriteLine("planned in " + timer.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s: " + plan.Submissions.Count + " pieces; bridges "
                    + plan.BridgesPlanned + "/" + plan.BridgesSkipped + " tunnels " + plan.TunnelsPlanned + "/" + plan.TunnelsSkipped + "; fingerprint "
                    + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()))).Replace("-", string.Empty).Substring(0, 16));
            return 0;
        }
        public static async Task<int> Run(string name, string folder)
        {
            TestPlace place = new[] { TestPlaces.Davis, TestPlaces.SanFrancisco, TestPlaces.Innsbruck, TestPlaces.Amsterdam, TestPlaces.MountHoreb, TestPlaces.Yosemite, TestPlaces.Monaco }
                .Single(p => p.Name == name);
            ISourceData recorded = TestPlaces.OpenRecording(place) ?? throw new Exception("no recording of " + name);
            RoadCatalogue catalogue = RoadsLayerTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Rail, Layer.Paths }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue,
                DetailLevel = DetailLevel.Everything,
                // The planner's timing lines, for studying where planning time goes.
                Log = line => { if (line.StartsWith("plan ", StringComparison.Ordinal)) Console.WriteLine(line); }
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);
            RoadsPlan plan = result.Plan.Roads ?? throw new Exception("roads not planned");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Roads);
            Directory.CreateDirectory(folder);
            Func<RoadSubmission, double> width = ShapeModel.Widths(catalogue);
            var at = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (RoadSubmission s in plan.Submissions) foreach (string id in new[] { s.StartEndpoint, s.EndEndpoint }) at[id] = at.TryGetValue(id, out int n) ? n + 1 : 1;
            string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
            var sb = new StringBuilder("piece\tfeature\tlevel\tprefab\twidth\tlength\tsx\tsz\tex\tez\tsid\teid\tsdeg\tedeg\tselev\teelev\tc1x\tc1z\tc2x\tc2z\tsh\teh\n");
            foreach (RoadSubmission s in plan.Submissions)
                sb.Append(string.Join("\t", s.PieceId, s.Feature.Replace('\t', ' '), s.Level.ToString(CultureInfo.InvariantCulture), s.PrefabId, F(width(s)), F(ShapeModel.LengthOf(s)),
                    F(s.Start.X), F(s.Start.Z), F(s.End.X), F(s.End.Z), s.StartEndpoint, s.EndEndpoint, at[s.StartEndpoint].ToString(CultureInfo.InvariantCulture), at[s.EndEndpoint].ToString(CultureInfo.InvariantCulture),
                    F(s.StartElevationMetres), F(s.EndElevationMetres), F(s.Control1.X), F(s.Control1.Z), F(s.Control2.X), F(s.Control2.Z), F(s.StartHeightMetres), F(s.EndHeightMetres))).Append('\n');
            File.WriteAllText(Path.Combine(folder, "pieces.tsv"), sb.ToString(), new UTF8Encoding(false));
            // The path pieces too (paths.tsv): where a path is lowered or raised, and how far.
            if (result.Plan.Paths?.Network is RoadsPlan paths)
            {
                var pb = new StringBuilder("piece\tfeature\tlevel\tprefab\tsx\tsz\tex\tez\tselev\teelev\tsh\teh\n");
                foreach (RoadSubmission s in paths.Submissions)
                    pb.Append(string.Join("\t", s.PieceId, s.Feature.Replace('\t', ' '), s.Level.ToString(CultureInfo.InvariantCulture), s.PrefabId, F(s.Start.X), F(s.Start.Z), F(s.End.X), F(s.End.Z),
                        F(s.StartElevationMetres), F(s.EndElevationMetres), F(s.StartHeightMetres), F(s.EndHeightMetres))).Append('\n');
                File.WriteAllText(Path.Combine(folder, "paths.tsv"), pb.ToString(), new UTF8Encoding(false));
            }
            var rb = new StringBuilder();
            foreach (ReportEntry e in report.Entries)
                rb.Append(e.Outcome).Append('\t').Append(e.Feature.Replace('\t', ' ')).Append('\t').Append(e.Reason.Replace('\t', ' ').Replace('\n', ' ')).Append('\n');
            File.WriteAllText(Path.Combine(folder, "roads-report.txt"), rb.ToString(), new UTF8Encoding(false));
            var cb = new StringBuilder("upper\tlower\tx\tz\tgap\tneed\n");
            foreach (RoadClearanceConflict c in plan.ClearanceConflicts)
                cb.Append(string.Join("\t", c.Upper.Feature, c.Lower.Feature, F(c.At.X), F(c.At.Z), F(c.GapMetres), F(c.ClearanceMetres))).Append('\n');
            File.WriteAllText(Path.Combine(folder, "conflicts.tsv"), cb.ToString(), new UTF8Encoding(false));
            foreach (string note in report.Notes) Console.WriteLine("note: " + (note.Length > 6000 ? note.Substring(0, 6000) + "..." : note));
            Console.WriteLine("dumped " + plan.Submissions.Count + " pieces, " + report.Entries.Count + " entries; bridges " + plan.BridgesPlanned + "/" + plan.BridgesSkipped
                + " tunnels " + plan.TunnelsPlanned + "/" + plan.TunnelsSkipped + "; clearance conflicts " + plan.ClearanceConflicts.Count);
            return 0;
        }
    }
}
