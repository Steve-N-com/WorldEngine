using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Tests
{
    internal static class FencesTests
    {
        private const string Xml = @"<osm>
  <node id=""1"" lat=""-0.001"" lon=""-0.001""/><node id=""2"" lat=""-0.001"" lon=""0.001""/>
  <node id=""3"" lat=""0.001"" lon=""0.001""/><node id=""4"" lat=""0.001"" lon=""-0.001""/>
  <node id=""5"" lat=""0"" lon=""-0.002""/><node id=""6"" lat=""0"" lon=""0.002""/>
  <node id=""7"" lat=""0.002"" lon=""-0.002""/><node id=""8"" lat=""0.002"" lon=""0.002""/>
  <node id=""9"" lat=""0.003"" lon=""-0.002""/><node id=""10"" lat=""0.003"" lon=""0.002""/>
  <node id=""11"" lat=""0"" lon=""-0.0005""/><node id=""12"" lat=""0"" lon=""0.0005""/>
  <way id=""50""><nd ref=""1""/><nd ref=""2""/><nd ref=""3""/></way>
  <way id=""51""><nd ref=""1""/><nd ref=""4""/><nd ref=""3""/></way>
  <way id=""101""><nd ref=""5""/><nd ref=""6""/><tag k=""barrier"" v=""fence""/></way>
  <way id=""102""><nd ref=""7""/><nd ref=""8""/><tag k=""barrier"" v=""fence""/></way>
  <way id=""103""><nd ref=""9""/><nd ref=""10""/><tag k=""barrier"" v=""hedge""/></way>
  <way id=""104""><nd ref=""7""/><nd ref=""999""/><nd ref=""8""/><tag k=""barrier"" v=""fence""/></way>
  <way id=""105""><nd ref=""11""/><nd ref=""12""/><tag k=""barrier"" v=""hedge""/></way>
  <relation id=""60""><member type=""way"" ref=""50"" role=""outer""/><member type=""way"" ref=""51"" role=""outer""/>
    <tag k=""type"" v=""multipolygon""/><tag k=""landuse"" v=""residential""/>
  </relation>
</osm>";

        public static async Task<int> Run()
        {
            var source = new FenceSource();
            ImportResult result = await ImportPlanner.PlanAsync(new ImportRequest(0, 0, Array.Empty<Layer>(), 2000), source, null, CancellationToken.None);
            Check(source.Fetches == 0 && result.Report.Layers.Count == 0, "an unselected Layer sends no request");

            var settings = PanelSettings.Parse("layersOff=Trees");
            Check(settings.Layers.Contains(Layer.Fences) && !settings.Layers.Contains(Layer.Trees), "older settings without a fence preference use the new default");
            settings.Layers = settings.Layers.Where(layer => layer != Layer.Fences).ToArray();
            Check(!PanelSettings.Parse(settings.ToText()).Layers.Contains(Layer.Fences), "explicit fence opt-out survives save and reload");

            var request = new ImportRequest(0, 0, new[] { Layer.Fences }, 2000)
            {
                FencePrefab = new FencePrefabCapability("fence-prefab", 2, 1),
                HedgePrefab = new FencePrefabCapability("hedge-prefab", 2, 1),
            };
            result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            LayerReport report = result.Report.Layers.Single();
            Check(source.Fetches == 1 && result.Plan.Fences != null, "fences plan independently of all other Layers");
            Check(result.Plan.Fences!.Submissions.Select(s => s.PrefabId).SequenceEqual(new[] { "fence-prefab", "hedge-prefab" }), "mapped rural fence and hedge use their own drawable prefab");
            Check(report.Built == 2 && report.Skipped == 3, "one report entry per source way");
            Check(report.Entries.Count(e => e.Outcome == Outcome.Skipped && e.Reason.Contains("built-up")) == 2, "a fence crossing the block and a hedge wholly inside it are left out");
            Check(report.Entries.Any(e => e.Feature.Contains("104") && e.Reason.Contains("missing")), "a missing middle node does not create an invented fence");
            RoadSubmission built = result.Plan.Fences.Submissions[0];
            report = result.Report.WithFenceReadback(result.Plan.Fences,
                new[] { (built.PrefabId, (System.Collections.Generic.IReadOnlyList<RoadPoint>)new[] { built.Start, built.End }) }).Layers.Single();
            Check(report.Built == 1 && report.Skipped == 4 && report.Entries.Any(e => e.Feature.Contains("103") && e.Reason.Contains("confirmed")),
                "readback only counts a fence whose geometry and prefab the game actually created");
            Check(report.Entries.Count(e => e.Reason.Contains("built-up")) == 2, "readback preserves original skip reasons");
            var tiledRequest = new ImportRequest(0, 0, new[] { Layer.Fences }, 14336)
            {
                FencePrefab = request.FencePrefab, HedgePrefab = request.HedgePrefab
            };
            source = new FenceSource { FailedTile = 2 };
            result = await ImportPlanner.PlanAsync(tiledRequest, source, null, CancellationToken.None);
            report = result.Report.Layers.Single();
            Check(source.Fetches == 4 && report.Built == 2 && report.Skipped == 3, "a missing tile leaves complete features from the other tiles, once per OSM ID");
            Check(report.Notes.Any(n => n.Contains("(south, west, north, east)") && n.Contains("503")), "tile bounds and technical cause are retained in the report");
            string problem = PanelTexts.ProblemLine(ImportSteps.NotPlanned(tiledRequest.Layers, result.Plan, result.Report).Single());
            Check(problem.StartsWith("Fences and hedges were skipped in part of the map:") && !problem.Contains("503"), "panel gives a short notice when fence coverage is partial");

            source = new FenceSource { FailedTile = 1 };
            result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            Check(result.Plan.Fences == null && ImportSteps.NotPlanned(request.Layers, result.Plan, result.Report).Count == 1,
                "an entirely unavailable fence download is still shown as a problem");

            // One built-up area mapped with holes but no outer boundary, near the hedge and far from the fence.
            string brokenNearHedge = Xml.Replace("</osm>", @"<node id=""13"" lat=""0.0035"" lon=""-0.0005""/><node id=""14"" lat=""0.0035"" lon=""0.0005""/>
  <node id=""15"" lat=""0.004"" lon=""0.0005""/><node id=""16"" lat=""0.004"" lon=""-0.0005""/>
  <way id=""52""><nd ref=""13""/><nd ref=""14""/><nd ref=""15""/><nd ref=""16""/><nd ref=""13""/></way>
  <relation id=""61""><member type=""way"" ref=""52"" role=""inner""/><tag k=""type"" v=""multipolygon""/><tag k=""landuse"" v=""commercial""/></relation>
</osm>");
            result = await ImportPlanner.PlanAsync(request, new FenceSource { Xml = brokenNearHedge }, null, CancellationToken.None);
            report = result.Report.Layers.Single();
            Check(report.Built == 1 && report.Entries.Any(e => e.Feature.Contains("102") && e.Outcome == Outcome.Built),
                "a built-up area without an outer boundary does not stop fences away from it");
            Check(report.Entries.Any(e => e.Feature.Contains("103") && e.Outcome == Outcome.Skipped && e.Reason.Contains("osm:relation:61") && e.Reason.Contains("incomplete")),
                "a hedge near the broken area is left out and names it");
            Check(report.Notes.Any(n => n.Contains("osm:relation:61") && n.Contains("100 m")), "the report names the broken area and the margin");

            string brokenUnplaced = Xml.Replace("</osm>", @"<relation id=""62""><member type=""way"" ref=""998"" role=""inner""/><tag k=""type"" v=""multipolygon""/><tag k=""landuse"" v=""commercial""/></relation>
</osm>");
            result = await ImportPlanner.PlanAsync(request, new FenceSource { Xml = brokenUnplaced }, null, CancellationToken.None);
            report = result.Report.Layers.Single();
            Check(report.Built == 0 && report.Entries.All(e => e.Outcome == Outcome.Skipped && e.Reason.Length > 0)
                && report.Notes.Any(n => n.Contains("osm:relation:62")),
                "a built-up area with no mapped part at all still leaves every fence out, with a reason");
            // Neither download can finish until the other starts. Waiting until the
            // placement pass to fetch the fences would deadlock on the climate result.
            var concurrent = new ConcurrentSource();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            result = await ImportPlanner.PlanAsync(new ImportRequest(0, 0, new[] { Layer.Climate, Layer.Fences }, 2000)
                { FencePrefab = request.FencePrefab, HedgePrefab = request.HedgePrefab }, concurrent, null, deadline.Token);
            Check(result.Plan.Fences?.Submissions.Count == 2 && concurrent.Fences.Fetches == 1,
                "fences download during another Layer and placement reuses the answer");
            Console.WriteLine("Fences tests: PASS (19 checks)");
            return 19;
        }

        private sealed class ConcurrentSource : ISourceData
        {
            public readonly FenceSource Fences = new FenceSource();
            private readonly TaskCompletionSource<bool> _fences = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _climate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public async Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                bool fence = request.Identity.Provider.DatasetId.Value == "osm-fences-and-blocks";
                (fence ? _fences : _climate).TrySetResult(true);
                await (fence ? _climate : _fences).Task.WaitAsync(token);
                return fence ? await Fences.FetchAsync(request, token)
                    : SourceResponse.Failed(System.Net.HttpStatusCode.ServiceUnavailable, "offline");
            }
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Fences: " + message);
        }

        private sealed class FenceSource : ISourceData
        {
            public int Fetches { get; private set; }
            public int FailedTile { get; set; }
            public string Xml { get; set; } = FencesTests.Xml;

            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                Check(request.Identity.Provider.DatasetId.Value == "osm-fences-and-blocks", "the Layer uses the fence and block source");
                Check(request.Servers.Count == 4 && request.Budget?.FirstBackoff != null, "tile downloads retry across the Overpass mirrors");
                Fetches++;
                if (Fetches == FailedTile)
                    return Task.FromResult(SourceResponse.Failed(System.Net.HttpStatusCode.ServiceUnavailable, "overpass-api.de HTTP 503"));
                return Task.FromResult(SourceResponse.Content(() => new MemoryStream(Encoding.UTF8.GetBytes(this.Xml))));
            }
        }
    }
}
