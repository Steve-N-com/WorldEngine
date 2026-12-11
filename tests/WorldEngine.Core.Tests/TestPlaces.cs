using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    internal sealed class TestPlace
    {
        public TestPlace(string name, double latitude, double longitude, double mapSizeMetres, params Layer[] recordedLayers)
        {
            Name = name; Latitude = latitude; Longitude = longitude; MapSizeMetres = mapSizeMetres; RecordedLayers = recordedLayers;
        }
        public string Name { get; }
        public double Latitude { get; }
        public double Longitude { get; }
        public double MapSizeMetres { get; }
        public Layer[] RecordedLayers { get; }

        /// <summary>Scales the recording covers; null for the default 1:1 and 200%.</summary>
        public double[]? RecordedScales { get; set; }
    }

    /// <summary>
    /// The test places and their recorded source data. A recording is a download-cache folder filled
    /// by running the planner once against the real services; tests replay it without a network.
    /// Recordings are too large for git and live in the folder named by the WORLDENGINE_RECORDINGS
    /// environment variable, by default %LOCALAPPDATA%\WorldEngine\recordings.
    /// </summary>
    internal static class TestPlaces
    {
        public static readonly TestPlace Davis = new TestPlace("davis", 38.5449, -121.7405, 14336d, Layer.Terrain, Layer.Water, Layer.Roads, Layer.Trees, Layer.NaturalResources, Layer.RoadUpgrades);
        public static readonly TestPlace SanFrancisco = new TestPlace("san-francisco", 37.7749, -122.4194, 14336d, Layer.Terrain, Layer.Water, Layer.Roads, Layer.Trees, Layer.NaturalResources, Layer.RoadUpgrades);
        public static readonly TestPlace Innsbruck = new TestPlace("innsbruck", 47.2692, 11.4041, 14336d, Layer.Terrain, Layer.Water, Layer.Roads, Layer.Trees, Layer.NaturalResources, Layer.RoadUpgrades);
        public static readonly TestPlace Amsterdam = new TestPlace("amsterdam", 52.3731, 4.8922, 14336d, Layer.Terrain, Layer.Water, Layer.Roads, Layer.Trees, Layer.NaturalResources, Layer.RoadUpgrades);
        // Recorded at 1:1 only, for the ground paint: section-grid farmland, and granite valley walls.
        public static readonly TestPlace MountHoreb = new TestPlace("mount-horeb", 43.01889, -89.72286, 14336d, Layer.Terrain, Layer.Water, Layer.Roads, Layer.Trees) { RecordedScales = new[] { 1d } };
        public static readonly TestPlace Yosemite = new TestPlace("yosemite", 37.743769, -119.532378, 14336d, Layer.Terrain, Layer.Water, Layer.Roads, Layer.Trees) { RecordedScales = new[] { 1d } };
        /// <summary>Steep coast (ticket #75); recorded at 1:1 only.</summary>
        public static readonly TestPlace Monaco = new TestPlace("monaco", 43.732349, 7.427683, 14336d, Layer.Terrain, Layer.Water, Layer.Roads, Layer.Paths, Layer.Trees, Layer.Ground) { RecordedScales = new[] { 1d } };
        /// <summary>The Elk Grove Boulevard / Black Swan Drive roundabout at its centre (issue #71); roads and water only, 1:1.</summary>
        public static readonly TestPlace ElkGrove = new TestPlace("elk-grove", 38.409089, -121.348848, 4096d, Layer.Roads, Layer.Water) { RecordedScales = new[] { 1d } };
        /// <summary>H-1 (Lunalilo Freeway) in its cutting under Pali Highway / School Street, exit 21B (the owner, 2026-11-14); terrain, water and roads, 1:1.</summary>
        public static readonly TestPlace Honolulu = new TestPlace("honolulu", 21.304547, -157.855676, 4096d, Layer.Terrain, Layer.Water, Layer.Roads) { RecordedScales = new[] { 1d } };
        /// <summary>
        /// Downtown Atlanta: the Downtown Connector (I-75/I-85) and I-20 stacked interchanges (the owner, 2026-11-15, ticket-128).
        /// Not recorded: the drivability command plans it from a download cache given with --cache (the game's own).
        /// </summary>
        public static readonly TestPlace Atlanta = new TestPlace("atlanta", 33.754466, -84.389815, 14336d, Layer.Terrain, Layer.Water, Layer.Roads) { RecordedScales = new[] { 1d } };
        /// <summary>Honolulu at the game's 14336 m, as the owner imports it (McCully Street bridge over the Ala Wai Canal, ticket-128); not recorded, planned from --cache.</summary>
        public static readonly TestPlace HonoluluCity = new TestPlace("honolulu-city", 21.304547, -157.855676, 14336d, Layer.Terrain, Layer.Water, Layer.Roads) { RecordedScales = new[] { 1d } };
        public static readonly TestPlace NewYork = new TestPlace("new-york", 40.7484, -73.9857, 14336d, Layer.Terrain, Layer.Water, Layer.Roads, Layer.Paths, Layer.Trees, Layer.Ground) { RecordedScales = new[] { 1d } };
        public static readonly TestPlace Chongqing = new TestPlace("chongqing", 29.563, 106.5516, 14336d, Layer.Terrain, Layer.Water, Layer.Roads, Layer.Paths, Layer.Trees, Layer.Ground) { RecordedScales = new[] { 1d } };
        public static readonly TestPlace Sacramento = new TestPlace("sacramento", 38.5816, -121.4944, 14336d, Layer.Climate) { RecordedScales = new[] { 1d } };
        /// <summary>Guanabara Bay around the mapped tidal flats near Ilha do Fundão (issue #103).</summary>
        public static readonly TestPlace RioTidalFlats = new TestPlace("rio-tidal-flats", -22.8673, -43.2202, 6000d, Layer.Terrain, Layer.Water, Layer.Ground) { RecordedScales = new[] { 1d } };
        internal static readonly TestPlace[] All = { Davis, SanFrancisco, Innsbruck, Amsterdam, MountHoreb, Monaco, Yosemite, ElkGrove, Honolulu, Atlanta, HonoluluCity, NewYork };

        /// <summary>Scales a recording covers: 1:1, plus 200% for the scale tests.</summary>
        private static readonly double[] RecordedScales = { 1d, 2d };

        /// <summary>The vanilla world heightmap width, four times the playable width, for the surroundings.</summary>
        public static double SurroundingsSizeMetres(TestPlace place) => 4d * place.MapSizeMetres;

        public static string RecordingsRoot
        {
            get
            {
                string? configured = Environment.GetEnvironmentVariable("WORLDENGINE_RECORDINGS");
                return string.IsNullOrWhiteSpace(configured)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorldEngine", "recordings")
                    : configured!;
            }
        }

        public static string RecordingFolder(TestPlace place, string? layer = null) => Path.Combine(RecordingsRoot, place.Name, layer ?? string.Empty);

        public static string CanopyRecordingFolder(TestPlace place)
        {
            string? root = Environment.GetEnvironmentVariable("WORLDENGINE_CANOPY_RECORDINGS");
            return Path.Combine(string.IsNullOrWhiteSpace(root) ? RecordingsRoot : root, place.Name, "canopy");
        }

        public static string SurfaceWaterRecordingFolder(TestPlace place)
        {
            string? root = Environment.GetEnvironmentVariable("WORLDENGINE_SURFACE_WATER_RECORDINGS");
            return Path.Combine(string.IsNullOrWhiteSpace(root) ? RecordingsRoot : root, place.Name, "surface-water");
        }

        internal static ISourceData? OpenHonoluluCityReplay()
        {
            string recording = RecordingFolder(HonoluluCity);
            if (!Directory.Exists(Path.Combine(recording, "requests")))
                recording = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "..", "LocalLow", "Colossal Order", "Cities Skylines II", "WorldEngine", "cache");
            return Directory.Exists(Path.Combine(recording, "requests"))
                ? new RecordedSourceData(recording, allowSameArea: true) : null;
        }

        /// <summary>
        /// Returns the replayer for a place, or null when the place has not been recorded. Either
        /// way the calling test is listed in the run's summary of place-level suites, as run or as
        /// skipped (see <see cref="PlaceSuites"/>).
        /// </summary>
        public static ISourceData? OpenRecording(TestPlace place, [CallerFilePath] string suiteFile = "")
        {
            string folder = RecordingFolder(place);
            string name = SuiteName(place, suiteFile);
            if (!Directory.Exists(Path.Combine(folder, "requests")))
            {
                PlaceSuites.Skip(name, place);
                return null;
            }
            PlaceSuites.Ran(name, 0);
            // Recorded bounds can differ from the rebuilt request by less than a metre.
            return new RecordedSourceData(folder, allowSameArea: true);
        }

        /// <summary>"davis RoadsLayerTests": a place-level suite is one test class for one place.</summary>
        public static string SuiteName(TestPlace place, [CallerFilePath] string suiteFile = "") =>
            place.Name + " " + Path.GetFileNameWithoutExtension(suiteFile.Replace('\\', '/').Substring(suiteFile.Replace('\\', '/').LastIndexOf('/') + 1));

        /// <summary>Console command: record &lt;place&gt; [climate]. Downloads the place's source data from the real services.</summary>
        public static async Task<int> Record(string name, bool climateOnly = false)
        {
            IEnumerable<TestPlace> places = All.Append(Chongqing).Append(climateOnly ? Sacramento : RioTidalFlats);
            TestPlace? place = places.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (place == null)
            {
                Console.Error.WriteLine("Unknown place '" + name + "'. Known: " + string.Join(", ", places.Select(p => p.Name)));
                return 2;
            }
            string folder = RecordingFolder(place, climateOnly ? "climate" : null);
            Console.WriteLine("Recording " + place.Name + " into " + folder);
            if (climateOnly)
            {
                using var source = new DownloadedSourceData(folder) { RefreshOldAnswers = false };
                ImportResult result = await ImportPlanner.PlanAsync(ClimateTests.Request(place), source, null, CancellationToken.None);
                Console.WriteLine(result.Report.ToText());
                return result.Plan.Climate == null ? 1 : 0;
            }
            using (var source = new DownloadedSourceData(folder) { RefreshOldAnswers = false })
            {
                foreach (double scale in place.RecordedScales ?? RecordedScales)
                {
                    Console.WriteLine("Scale " + scale);
                    var request = new ImportRequest(place.Latitude, place.Longitude, place.RecordedLayers, place.MapSizeMetres, scale,
                        surroundingsSizeMetres: SurroundingsSizeMetres(place))
                    {
                        RoadCatalogue = RoadsLayerTests.FixtureCatalogue()
                    };
                    var progress = new ConsoleProgress();
                    ImportResult result = await ImportPlanner.PlanAsync(request, source, progress, CancellationToken.None);
                    Console.WriteLine(result.Report.ToText());
                }
            }
            return 0;
        }

        private sealed class ConsoleProgress : IProgress<string>
        {
            public void Report(string value) => Console.WriteLine("  " + value);
        }
    }
}
