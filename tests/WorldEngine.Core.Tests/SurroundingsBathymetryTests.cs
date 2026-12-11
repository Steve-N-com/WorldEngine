using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Tests
{
    internal static class SurroundingsBathymetryTests
    {
        private const string Feature = "Surroundings sea floor";

        public static async Task<int> Run(string? evidenceFolder = null)
        {
            int checks = await KeepsShelf(TestPlaces.Chongqing, "outside", false);
            checks += await KeepsShelf(TestPlaces.SanFrancisco, "bathymetry request failed", true);
            checks += await ReplayCoast(TestPlaces.SanFrancisco, "NOAA", -20, evidenceFolder);
            checks += await ReplayCoast(TestPlaces.Monaco, "EMODnet", -100, evidenceFolder);
            return checks;
        }

        public static async Task<int> Record(string name)
        {
            TestPlace? place = new[] { TestPlaces.SanFrancisco, TestPlaces.Monaco }.FirstOrDefault(p => p.Name == name);
            if (place == null) { Console.Error.WriteLine("Bathymetry recordings use san-francisco or monaco."); return 2; }
            string baseFolder = TestPlaces.RecordingFolder(place);
            if (!Directory.Exists(Path.Combine(baseFolder, "requests")))
            {
                Console.Error.WriteLine("Record the base place first: " + baseFolder);
                return 2;
            }
            string extraFolder = TestPlaces.RecordingFolder(place, "bathymetry");
            Console.WriteLine("Recording " + place.Name + " bathymetry into " + extraFolder);
            using var downloads = new DownloadedSourceData(extraFolder, Console.WriteLine) { RefreshOldAnswers = false };
            var sources = new AdditionalSource(new RecordedSourceData(baseFolder), downloads);
            ImportResult plan = await Plan(place, sources, true);
            Console.WriteLine(plan.Report.ToText());
            return SeaFloor(plan)?.Outcome == Outcome.Approximated ? 0 : 1;
        }

        private static async Task<int> ReplayCoast(TestPlace place, string provider, float expectedDeeperThan, string? evidenceFolder)
        {
            string baseFolder = TestPlaces.RecordingFolder(place), extraFolder = TestPlaces.RecordingFolder(place, "bathymetry");
            string suite = TestPlaces.SuiteName(place) + " coastal data";
            if (!Directory.Exists(Path.Combine(baseFolder, "requests")) || !Directory.Exists(Path.Combine(extraFolder, "requests")))
                return PlaceSuites.Skip(suite, place, "bathymetry recording", "bathymetry");

            var original = new RecordedSourceData(baseFolder);
            var source = new AdditionalSource(original, new RecordedSourceData(extraFolder));
            ImportResult baseline = await Plan(place, source, false);
            ImportResult preview = await Plan(place, source, true);
            SurroundingsPlan before = Surroundings(baseline), after = Surroundings(preview);
            ReportEntry entry = SeaFloor(preview) ?? throw new Exception("No preview outcome: " + preview.Report.ToText());
            Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains(provider), place.Name + " credits its regional source: " + entry.Reason);
            Check(SeaFloor(baseline) == null, place.Name + " requires an opt-in");
            Check(baseline.Plan.Terrain!.HeightsR16.AsSpan().SequenceEqual(preview.Plan.Terrain!.HeightsR16),
                place.Name + " has the same playable terrain");

            int outsideSamples = 0, deeper = 0;
            float min = 0, maxChanged = float.NegativeInfinity;
            int n = after.Resolution;
            double spacing = after.SizeMetres / (n - 1);
            for (int row = 0; row < n; row += 8)
                for (int column = 0; column < n; column += 8)
                {
                    double squareDistance = Math.Max(Math.Abs(row * spacing - after.SizeMetres / 2), Math.Abs(column * spacing - after.SizeMetres / 2));
                    float oldHeight = before.HeightMetres(row, column), height = after.HeightMetres(row, column);
                    if (squareDistance <= place.MapSizeMetres / 2)
                    {
                        Check(height == oldHeight, place.Name + " keeps the playable square within the world heightmap");
                        continue;
                    }
                    if (squareDistance <= place.MapSizeMetres * 9 / 16) continue; // Beyond the playable join band.
                    outsideSamples++;
                    Check(height <= oldHeight, place.Name + " never raises the shelf");
                    if (oldHeight > 0.5f) Check(height == oldHeight, place.Name + " preserves land in the surroundings");
                    if (oldHeight - height <= 0.5f) continue;
                    Check(Math.Abs(oldHeight + 4f) < 0.15f || oldHeight < -4f, place.Name + " deepens the old shelf");
                    deeper++;
                    min = Math.Min(min, height);
                    maxChanged = Math.Max(maxChanged, height);
                }

            Check(deeper >= outsideSamples / 50 && min < expectedDeeperThan && maxChanged - min > 5f,
                place.Name + " has a non-flat sea floor deeper than " + expectedDeeperThan + " m across the surrounding ocean");
            Check(min >= after.HeightOffsetMetres - 0.01d, place.Name + " respects the game's minimum height");
            if (place == TestPlaces.Monaco)
                Check(after.HeightMetres(n - 1, n / 20) < -100 && after.HeightMetres(n - 1, 19 * n / 20) < -100,
                    "Monaco's deep Mediterranean floor reaches both south corners of the surroundings");
            ImportResult repeat = await Plan(place, source, true);
            Check(after.HeightsR16.AsSpan().SequenceEqual(Surroundings(repeat).HeightsR16), place.Name + " replay is deterministic");
            Console.WriteLine(place.Name + ": " + entry.Reason + FormattableString.Invariant($"; sampled minimum {min:F1} m"));

            if (evidenceFolder != null) WriteEvidence(place, before, after, entry, evidenceFolder);
            return PlaceSuites.Ran(suite, place == TestPlaces.Monaco ? 9 : 8);
        }

        private static void WriteEvidence(TestPlace place, SurroundingsPlan before, SurroundingsPlan after, ReportEntry outcome, string folder)
        {
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, place.Name);
            File.WriteAllBytes(file + "-shelf.r16", before.HeightsR16);
            File.WriteAllBytes(file + "-preview.r16", after.HeightsR16);
            File.WriteAllLines(file + ".txt", new[]
            {
                FormattableString.Invariant($"{after.Resolution} {after.SizeMetres:R} {place.MapSizeMetres:R} {after.HeightScaleMetres:R} {after.HeightOffsetMetres:R}"),
                outcome.Reason
            });
        }

        private static async Task<int> KeepsShelf(TestPlace place, string why, bool failBathymetry)
        {
            ISourceData? recording = TestPlaces.OpenRecording(place);
            if (recording == null) return 0;
            var source = new BathymetryFailure(recording);
            ImportResult baseline = await Plan(place, source, false);
            ImportResult preview = await Plan(place, source, true);
            Check(Surroundings(baseline).HeightsR16.AsSpan().SequenceEqual(Surroundings(preview).HeightsR16),
                place.Name + " keeps the original surroundings when the preview cannot use regional data");
            Check(source.Requested == failBathymetry, place.Name + " only requests bathymetry in its applicable region");
            ReportEntry entry = SeaFloor(preview) ?? throw new Exception("Missing shelf fallback: " + preview.Report.ToText());
            Check(entry.Outcome == Outcome.Skipped && entry.Reason.Contains("-4 m shelf") && entry.Reason.Contains(why),
                place.Name + " reports why the shelf was kept: " + entry.Reason);
            Console.WriteLine(place.Name + ": " + entry.Reason);
            return 3;
        }

        private static ReportEntry? SeaFloor(ImportResult result) =>
            result.Report.Layers.Single(l => l.Layer == Layer.Terrain).Entries.SingleOrDefault(e => e.Feature == Feature);

        private static Task<ImportResult> Plan(TestPlace place, ISourceData source, bool preview)
        {
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water }, place.MapSizeMetres,
                surroundingsSizeMetres: TestPlaces.SurroundingsSizeMetres(place));
            if (preview) request.PreviewBathymetry = true;
            return ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
        }

        private static SurroundingsPlan Surroundings(ImportResult result) => result.Plan.Terrain?.Surroundings
            ?? throw new Exception("Missing surroundings: " + result.Report.ToText());

        private static void Check(bool condition, string expectation)
        {
            if (!condition) throw new Exception("Check failed: " + expectation);
        }

        private sealed class AdditionalSource : ISourceData
        {
            private readonly ISourceData _original;
            private readonly ISourceData _additional;

            public AdditionalSource(ISourceData original, ISourceData additional)
            {
                _original = original; _additional = additional;
            }

            public async Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                SourceResponse response = await _original.FetchAsync(request, token);
                if (response.Succeeded) return response;
                string provider = request.Identity.Provider.ProviderId.Value;
                // Fill only the new sea-floor and ocean-mask requests, preserving the frozen playable sources.
                return provider == "noaa-ncei" || provider == "emodnet" || provider == "openfreemap"
                    ? await _additional.FetchAsync(request, token) : response;
            }
        }

        private sealed class BathymetryFailure : ISourceData
        {
            private readonly ISourceData _recording;

            public BathymetryFailure(ISourceData recording) => _recording = recording;

            public bool Requested { get; private set; }

            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                if (request.Identity.Provider.ProviderId.Value == "noaa-ncei" || request.Identity.Provider.ProviderId.Value == "emodnet")
                {
                    Requested = true;
                    return Task.FromResult(SourceResponse.Failed(System.Net.HttpStatusCode.ServiceUnavailable, "bathymetry request failed"));
                }
                return _recording.FetchAsync(request, token);
            }
        }
    }
}
