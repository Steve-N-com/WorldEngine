using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Best-effort behaviour through the plan seam: Layer selection decides what is downloaded, a
    /// failed download or a failing Layer is reported and the rest still plans, and a cancel is a
    /// cancel, never a skip.
    /// </summary>
    internal static class BestEffortImportTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await UncheckedLayersSendNoRequests();
            checks += await EveryNonTerrainSourceFailingStillPlansTerrain();
            checks += await TerrainFailingStillPlansTheSea();
            checks += await ALayerWhosePlannerThrowsDoesNotStopTheOthers();
            checks += await CancelPropagatesAsACancel();
            checks += await AProvidersOwnCancellationFailsOnlyItsLayer();
            checks += await APreviouslyImportedPlacePlansWithoutTheNetwork();
            checks += await OpenStreetMapDownloadsTrySeveralServers();
            checks += TheReportReadsBackFromJson();
            Console.WriteLine("Best-effort Import tests: PASS (" + checks + " checks)");
            return checks;
        }

        // Review i2: an OperationCanceledException the Import did not ask for (a provider's own
        // timeout) is a failure of that Layer, not a cancel of the whole Import.
        private static async Task<int> AProvidersOwnCancellationFailsOnlyItsLayer()
        {
            var place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return Skip(place, "a stray cancellation in one Layer");

            // The terrain planner throws a cancellation of its own (not the Import's token).
            var progress = new ActionProgress(step =>
            {
                if (step.StartsWith("Terrain: fitting", StringComparison.Ordinal)) throw new OperationCanceledException("a provider timed out");
            });
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, progress, CancellationToken.None);
            Check(result.Plan.Terrain == null && result.Report.Layers.Single(l => l.Layer == Layer.Terrain).Entries.Last().Reason.Contains("timed out"),
                "the terrain Layer is skipped with the stray cancellation, the Import is not cancelled: " + Reasons(result));
            Check(result.Plan.Water != null, "the water Layer still plans: " + Reasons(result));
            return 2;
        }
        private static async Task<int> UncheckedLayersSendNoRequests()
        {
            var place = TestPlaces.Davis;
            var none = new CountingSource(null, _ => true);
            await ImportPlanner.PlanAsync(new ImportRequest(place.Latitude, place.Longitude, new Layer[0], place.MapSizeMetres), none, null, CancellationToken.None);
            Check(none.Requests.IsEmpty, "an Import with no Layers checked sends no requests: " + string.Join(", ", none.Requests.Select(r => r.Identity.Provider.DatasetId.Value)));

            foreach (Layer only in AllLayers)
            {
                var source = new CountingSource(null, _ => true);
                var request = Request(place, only);
                await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
                foreach (Layer other in AllLayers.Where(l => l != only))
                    Check(!source.Requests.Any(r => LayersOf(r).Contains(other) && !LayersOf(r).Contains(only)),
                        other + " is unchecked, so an Import of " + only + " sends it no requests: " + string.Join(", ", source.Requests.Select(r => r.Identity.Provider.DatasetId.Value)));
            }
            return 1 + AllLayers.Length;
        }

        private static async Task<int> EveryNonTerrainSourceFailingStillPlansTerrain()
        {
            var place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return Skip(place, "every non-terrain source failing");

            var source = new CountingSource(recorded, r => !LayersOf(r).Contains(Layer.Terrain));
            var request = Request(place, AllLayers);
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);

            Check(result.Plan.Terrain != null, "the terrain is planned when every other source fails: " + Reasons(result));
            int checks = 1;
            foreach (Layer layer in AllLayers.Where(l => l != Layer.Terrain))
            {
                // A Layer with its own downloads names the failed download; one built on another
                // Layer's data (road names on roads) names what it is missing.
                LayerReport report = result.Report.Layers.Single(l => l.Layer == layer);
                bool downloads = source.Requests.Any(r => LayersOf(r).Contains(layer))
                    && (layer != Layer.RoadUpgrades || result.Plan.Roads?.SourceDataset != null);
                Check(report.Entries.Any(e => e.Outcome == Outcome.Skipped && e.Reason.Length > 0
                    && (!downloads || e.Reason.IndexOf("network unreachable", StringComparison.Ordinal) >= 0)),
                    layer + " is reported as skipped with its cause: " + Reasons(result));
                checks++;
            }
            return checks;
        }

        private static async Task<int> TerrainFailingStillPlansTheSea()
        {
            // Water does not depend on terrain: without a terrain plan the sea is planned uncarved.
            var place = TestPlaces.SanFrancisco;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return Skip(place, "terrain failing");

            var source = new CountingSource(recorded, r => LayersOf(r).Contains(Layer.Terrain));
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);

            Check(result.Plan.Terrain == null, "the terrain plan is empty when every elevation download fails");
            Check(result.Report.Layers.Single(l => l.Layer == Layer.Terrain).Entries.Any(e => e.Outcome == Outcome.Skipped
                && e.Reason.IndexOf("network unreachable", StringComparison.Ordinal) >= 0), "the terrain skip names the failed download: " + Reasons(result));
            Check(result.Plan.Water != null && result.Plan.Water.HasSea, "San Francisco's sea is still planned without terrain: " + Reasons(result));
            ReportEntry sea = result.Report.Layers.Single(l => l.Layer == Layer.Water).Entries.Single(e => e.Feature == "Sea");
            Check(sea.Outcome == Outcome.Approximated && sea.Reason.Length > 0, "the uncarved sea is reported as approximated: " + sea.Outcome + " " + sea.Reason);
            return 4;
        }

        private static async Task<int> ALayerWhosePlannerThrowsDoesNotStopTheOthers()
        {
            var place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return Skip(place, "a Layer whose planner throws");

            // The terrain planner throws after its downloads, outside anything the terrain Layer itself guards.
            var progress = new ActionProgress(step =>
            {
                if (step.StartsWith("Terrain: fitting", StringComparison.Ordinal)) throw new InvalidOperationException("planner bug");
            });
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(request, recorded, progress, CancellationToken.None);

            Check(result.Plan.Terrain == null, "the throwing terrain Layer has no plan");
            ReportEntry failure = result.Report.Layers.Single(l => l.Layer == Layer.Terrain).Entries.Last();
            Check(failure.Outcome == Outcome.Skipped && failure.Reason.Contains("planner bug"), "the terrain Layer is reported skipped with the exception: " + Reasons(result));
            Check(result.Plan.Water != null, "the water Layer still plans after the terrain Layer threw: " + Reasons(result));
            return 3;
        }

        private static async Task<int> CancelPropagatesAsACancel()
        {
            var place = TestPlaces.Davis;
            var request = Request(place, AllLayers);

            // Cancelled while downloading: the first request cancels, as a downloader would on Cancel.
            using (var cancel = new CancellationTokenSource())
            {
                var source = new CancellingSource(cancel);
                Check(await ThrowsCancel(ImportPlanner.PlanAsync(request, source, null, cancel.Token)), "a cancel during downloads ends planning as a cancel, not a report");
                Check(source.Count <= 8, "a cancel during downloads stops promptly: " + source.Count + " requests were sent");
            }

            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 2 + Skip(place, "cancel while planning");

            // Cancelled after the terrain's last download, while it computes: the next Layer does not start.
            using (var cancel = new CancellationTokenSource())
            {
                var progress = new ActionProgress(step => { if (step.StartsWith("Terrain: fitting", StringComparison.Ordinal)) cancel.Cancel(); });
                var source = new CountingSource(recorded, _ => false);
                Check(await ThrowsCancel(ImportPlanner.PlanAsync(request, source, progress, cancel.Token)), "a cancel while planning ends planning as a cancel, not a skip");
            }
            return 3;
        }

        private static async Task<int> APreviouslyImportedPlacePlansWithoutTheNetwork()
        {
            // A recording is the download cache of an earlier Import of the place. The game's
            // downloader over that cache, with every network request failing, plans the same place.
            // Nothing is stored for a failed request, so the recording is only read.
            var place = TestPlaces.Davis;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return Skip(place, "a previously imported place offline");
            var request = Request(place, Layer.Terrain, Layer.Water, Layer.Roads);
            ImportResult expected = await ImportPlanner.PlanAsync(request, recorded, null, CancellationToken.None);

            var network = new NoNetwork();
            ImportResult offline;
            // The recording's age must not change the outcome (refreshing old answers: DownloadBudgetTests).
            using (var downloads = new DownloadedSourceData(TestPlaces.RecordingFolder(place), network) { RefreshOldAnswers = false })
                offline = await ImportPlanner.PlanAsync(request, downloads, null, CancellationToken.None);

            Check(offline.Plan.Terrain != null && expected.Plan.Terrain != null
                && offline.Plan.Terrain.HeightsR16.SequenceEqual(expected.Plan.Terrain.HeightsR16), "the terrain plans from the cache alone: " + Reasons(offline));
            Check(offline.Plan.Water != null && offline.Plan.Roads != null && expected.Plan.Roads != null && offline.Report.ToText() == expected.Report.ToText(),
                "the water and roads plan from the cache alone and the report is unchanged: " + Reasons(offline));
            return 2;
        }

        private static async Task<int> OpenStreetMapDownloadsTrySeveralServers()
        {
            // Every Overpass server answers "busy": the download moves on to the next server
            // instead of asking the same one again.
            var context = Geometry.MapCoordinateContext.CreateSquare(new Geodesy.Wgs84Coordinate(TestPlaces.Davis.Latitude, TestPlaces.Davis.Longitude), 2000d);
            var request = new Providers.OSM.OpenStreetMapTransportProvider().Plan(context, "2026-11-11").Slices[0].Request;
            var network = new BusyNetwork();
            string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "worldengine-overpass-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var downloads = new DownloadedSourceData(folder, network))
                {
                    SourceResponse response = await downloads.FetchAsync(request, CancellationToken.None);
                    Check(!response.Succeeded, "every server is busy, so the download fails");
                }
            }
            finally
            {
                if (System.IO.Directory.Exists(folder)) System.IO.Directory.Delete(folder, true);
            }

            var hosts = network.Requests.Select(r => r.RequestUri!.Host).ToList();
            Check(hosts.Distinct().Count() >= 3, "the download tries at least three Overpass servers: " + string.Join(", ", hosts));
            Check(hosts.Take(hosts.Distinct().Count()).Distinct().Count() == hosts.Distinct().Count(), "no server is asked twice before every server was asked once: " + string.Join(", ", hosts));
            Check(network.Requests.All(r => r.RequestUri!.Scheme == "https"), "every server is reached over HTTPS");
            Check(network.Requests.All(r => r.Headers.All(h => h.Key == "Accept" || h.Key == "User-Agent")
                && r.Headers.UserAgent.ToString().IndexOf('@') < 0), "requests carry no personal information, only a generic client name");
            return 4;
        }

        private static int TheReportReadsBackFromJson()
        {
            var report = new ImportReport(new[]
            {
                new LayerReport(Layer.Terrain, new[] { new ReportEntry(Outcome.Built, "Elevation", "USGS 3DEP") }),
                new LayerReport(Layer.Water, new[] { new ReportEntry(Outcome.Skipped, "Sea", "download failed (\"503\"\nC:\\cache)") })
            });
            using (var json = System.Text.Json.JsonDocument.Parse(report.ToJson()))
            {
                var layers = json.RootElement.GetProperty("layers");
                Check(layers.GetArrayLength() == 2 && layers[1].GetProperty("layer").GetString() == "Water"
                    && layers[1].GetProperty("skipped").GetInt32() == 1 && layers[0].GetProperty("built").GetInt32() == 1, "the JSON report counts outcomes per Layer");
                var entry = layers[1].GetProperty("entries")[0];
                Check(entry.GetProperty("outcome").GetString() == "Skipped" && entry.GetProperty("feature").GetString() == "Sea"
                    && entry.GetProperty("reason").GetString() == "download failed (\"503\"\nC:\\cache)", "the JSON report keeps each reason exactly");
            }
            return 2;
        }

        /// <summary>A network on which every server answers 503 and records what it was asked.</summary>
        private sealed class BusyNetwork : System.Net.Http.HttpMessageHandler
        {
            public ConcurrentQueue<System.Net.Http.HttpRequestMessage> Requests { get; } = new ConcurrentQueue<System.Net.Http.HttpRequestMessage>();

            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Enqueue(request);
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
            }
        }

        /// <summary>A network on which every request fails.</summary>
        private sealed class NoNetwork : System.Net.Http.HttpMessageHandler
        {
            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
                throw new System.Net.Http.HttpRequestException("no network in this test");
        }

        private static async Task<bool> ThrowsCancel(Task<ImportResult> planning)
        {
            try
            {
                await planning;
                return false;
            }
            catch (OperationCanceledException)
            {
                return true;
            }
        }

        private static string Reasons(ImportResult result) =>
            string.Join("; ", result.Report.Layers.SelectMany(l => l.Entries.Select(e => l.Layer + " " + e.Outcome + " " + e.Feature + ": " + e.Reason)));

        private static int Skip(TestPlace place, string what)
        {
            Console.WriteLine("SKIP " + what + ": no recording at " + TestPlaces.RecordingFolder(place)
                + ". Record it with: dotnet run --project tests/WorldEngine.Core.Tests -c Release -- record " + place.Name);
            return 0;
        }

        /// <summary>A request for the place at 1:1 with the test road catalogue, so the Roads Layer can plan.</summary>
        private static ImportRequest Request(TestPlace place, params Layer[] layers) =>
            new ImportRequest(place.Latitude, place.Longitude, layers, place.MapSizeMetres) { RoadCatalogue = RailTests.FixtureCatalogue(), RoadRetryPause = TimeSpan.Zero };
        private static Layer[] AllLayers => ImportPlan.ApplyOrder.ToArray();

        /// <summary>
        /// The Layers a request is for, by its provider and dataset. The
        /// OpenFreeMap tiles carry water and also parks and orchards, so both Layers request them;
        /// the Roads Layer reads its roads from them when OpenStreetMap does not answer. The Rail Layer
        /// reads the same OpenStreetMap download as the roads.
        /// </summary>
        private static Layer[] LayersOf(DownloadRequestSpec request)
        {
            string provider = request.Identity.Provider.ProviderId.Value;
            string dataset = request.Identity.Provider.DatasetId.Value;
            if (dataset == "osm-transit-stops") return new[] { Layer.TransitStops };
            if (dataset == "osm-fences-and-blocks") return new[] { Layer.Fences };
            if (dataset == "osm-street-trees") return new[] { Layer.Trees, Layer.RoadUpgrades };
            if (dataset == "osm-tree-types") return new[] { Layer.Trees };
            if (provider.IndexOf("openfreemap", StringComparison.OrdinalIgnoreCase) >= 0) return new[] { Layer.Water, Layer.Trees, Layer.Roads, Layer.Ground, Layer.NaturalResources, Layer.Rail };
            if (provider == "usgs-mrds") return new[] { Layer.NaturalResources };
            if (provider == ClimateLayer.ProviderName) return new[] { Layer.Climate };
            if (provider.IndexOf("usgs", StringComparison.OrdinalIgnoreCase) >= 0
                || provider.IndexOf("copernicus", StringComparison.OrdinalIgnoreCase) >= 0) return new[] { Layer.Terrain };
            if (provider == "openstreetmap") return new[] { Layer.Roads, Layer.Rail, Layer.Paths };
            if (provider == "esa-worldcover") return new[] { Layer.Trees, Layer.Ground, Layer.NaturalResources };

            throw new Exception("No Layer is known for provider " + provider + "; add it to BestEffortImportTests.LayersOf.");
        }

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        private sealed class ActionProgress : IProgress<string>
        {
            private readonly Action<string> _action;
            public ActionProgress(Action<string> action) { _action = action; }
            public void Report(string value) => _action(value);
        }

        /// <summary>Cancels on the first request and then behaves like a downloader whose token was cancelled.</summary>
        private sealed class CancellingSource : ISourceData
        {
            private readonly CancellationTokenSource _cancel;
            private int _count;
            public CancellingSource(CancellationTokenSource cancel) { _cancel = cancel; }
            public int Count => _count;

            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                Interlocked.Increment(ref _count);
                _cancel.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(SourceResponse.Failed(null, "unreachable"));
            }
        }

        /// <summary>Records each request; fails those <c>fails</c> picks and passes the rest to <c>inner</c>.</summary>
        private sealed class CountingSource : ISourceData
        {
            private readonly ISourceData? _inner;
            private readonly Func<DownloadRequestSpec, bool> _fails;

            public CountingSource(ISourceData? inner, Func<DownloadRequestSpec, bool> fails) { _inner = inner; _fails = fails; }

            public ConcurrentQueue<DownloadRequestSpec> Requests { get; } = new ConcurrentQueue<DownloadRequestSpec>();

            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                Requests.Enqueue(request);
                return _inner == null || _fails(request)
                    ? Task.FromResult(SourceResponse.Failed(null, "network unreachable"))
                    : _inner.FetchAsync(request, token);
            }
        }
    }
}
