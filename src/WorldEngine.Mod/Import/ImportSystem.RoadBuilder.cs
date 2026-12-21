using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Colossal.UI.Binding;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Core.Roads;
using WorldEngine.Mod.Bridge;
using WorldEngine.Mod.UI;
using RoadType = WorldEngine.Core.Roads.RoadType;

namespace WorldEngine.Mod.Import
{
    public sealed partial class ImportSystem
    {
        private static readonly string[] RoadBuilderComparisons = { "Small Road", "Small Road Oneway - 1 lane", "Alley", "Alley Oneway" };
        private bool _wantRoadBuilder = PanelDefaults.WantRoadBuilder;
        /// <summary>This Import asked for Road Builder types (PanelModel.UsesRoadBuilder at its start).</summary>
        private bool _roadBuilderChosen;
        private bool _roadBuilderFailed;
        private DateTime _nextRoadBuilderCheck;
        private RoadBuilderRoads? _roadBuilderProbe;
        private Stopwatch? _roadBuilderTimer;
        private List<RoadBuilderMeasurement>? _roadBuilderMeasurements;
        private string? _roadBuilderCataloguePath;
        private readonly Dictionary<string, (RoadType Road, PrefabBase Prefab, string Name)> _roadBuilderTypes =
            new Dictionary<string, (RoadType, PrefabBase, string)>(StringComparer.Ordinal);

        private void CreateRoadBuilderBindings()
        {
            string group = WorldEnginePanelSystem.BindingGroup;
            AddBinding(new TriggerBinding(group, "toggleRoadBuilder", ToggleRoadBuilder));
        }

        private void ToggleRoadBuilder()
        {
            // The option is shown and enabled only while Road Builder is present and usable.
            if (_step != Step.Idle || !_panel.RoadBuilderPresent || _panel.RoadBuilderReason.Length != 0) return;
            _wantRoadBuilder = !_wantRoadBuilder;
            _panel.WantRoadBuilder = _wantRoadBuilder;
        }

        /// <summary>
        /// Whether Road Builder is present (RoadBuilderRoads.IsLoaded) and, only then, whether it is
        /// usable. Without it nothing is connected and the panel says nothing about it.
        /// </summary>
        private RoadBuilderRoads? CheckRoadBuilder()
        {
            _nextRoadBuilderCheck = DateTime.UtcNow.AddSeconds(1);
            bool present;
            try { present = RoadBuilderRoads.IsLoaded(); }
            catch { present = false; }
            RoadBuilderRoads? roads = null;
            string reason = PanelTexts.RoadBuilderFailed;
            if (present && !_roadBuilderFailed)
            {
                try { roads = RoadBuilderRoads.Connect(World, out reason); }
                catch (Exception ex) { reason = PanelTexts.RoadBuilderUnavailable(FirstLine(ex)); }
            }
            _panel.RoadBuilderPresent = present;
            _panel.RoadBuilderReason = present ? reason ?? string.Empty : string.Empty;
            _panel.WantRoadBuilder = _wantRoadBuilder;
            return roads;
        }

        private void StartRoadBuilderProbe()
        {
            // Snapshot the option and current provider before planning starts on the worker.
            RoadBuilderRoads? roads = CheckRoadBuilder();
            _roadBuilderChosen = PanelModel.UsesRoadBuilder(_panel) && roads != null;
            if (!_roadBuilderChosen)
            {
                if (_wantRoadBuilder && _panel.RoadBuilderPresent && !_roadBuilderFailed)
                    ImportLog.Write("Road Builder: " + _panel.RoadBuilderReason + " The Import uses the game's own roads.");
                return;
            }
            _roadBuilderProbe = roads;
            _roadBuilderTimer = Stopwatch.StartNew();
        }

        private bool StepRoadBuilderProbe()
        {
            if (_roadBuilderProbe == null) return true;
            try
            {
                bool timedOut = _roadBuilderTimer!.Elapsed.TotalSeconds >= 10;
                if (_roadBuilderMeasurements == null)
                {
                    bool ready = _roadBuilderProbe.Ready;
                    if (!ready && !timedOut) return false;
                    if (ready)
                    {
                        _roadBuilderTimer.Restart();
                        timedOut = false;
                    }
                    _roadBuilderMeasurements = new List<RoadBuilderMeasurement>();
                    var recipes = RoadBuilderRecipe.All.Concat(RoadBuilderRecipe.TramVariants);
                    if (ImportExperiments.MedianWays.Count != 0) recipes = recipes.Concat(new[] { RoadBuilderRecipe.WideMedian });
                    foreach (RoadBuilderRecipe recipe in recipes)
                    {
                        var measurement = new RoadBuilderMeasurement(recipe.Name, recipe);
                        _roadBuilderMeasurements.Add(measurement);
                        if (!ready) measurement.Error = "generation data and initializer did not become ready";
                        else
                        {
                            try { measurement.Prefab = _roadBuilderProbe.Register(recipe); }
                            catch (Exception ex) { measurement.Error = FirstLine(ex); }
                        }
                    }
                    var registry = World.GetExistingSystemManaged<PrefabSystem>();
                    foreach (string name in RoadBuilderComparisons)
                    {
                        registry.TryGetPrefab(new PrefabID("RoadPrefab", name), out PrefabBase prefab);
                        _roadBuilderMeasurements.Add(new RoadBuilderMeasurement(name, null) { Prefab = prefab });
                    }
                }

                var inspector = new RoadPrefabCapabilityInspector(World);
                var subsections = GetBufferLookup<NetSubSection>(true);
                var sectionPieces = GetBufferLookup<NetSectionPiece>(true);
                var pieceData = GetComponentLookup<NetPieceData>(true);
                var vertexMatch = GetComponentLookup<NetVertexMatchData>(true);
                foreach (RoadBuilderMeasurement measurement in _roadBuilderMeasurements)
                {
                    if (measurement.Error != null || measurement.Geometry != null) continue;
                    // A tram variant waits until its plain recipe has been measured.
                    if (measurement.Recipe?.TramOf is { } of
                        && _roadBuilderMeasurements.Any(m => m.Recipe?.Id == of && m.Geometry == null && m.Error == null)) continue;
                    try
                    {
                        if (measurement.Prefab != null && inspector.MeasureRegisteredRoad(measurement.Prefab, subsections, sectionPieces) is { } measured)
                        {
                            var road = measured.Road;
                            measurement.Geometry = $"prefab={road.PrefabId}\twidth={Number(road.WidthMeters)} m"
                                + $"\tforward={Count(road.ForwardLanes)}\tbackward={Count(road.BackwardLanes)}\tone-way={road.OneWay}"
                                + $"\tmin edge={Number(road.MinimumEdgeLengthMeters)} m\tnode offset={Number(road.NodeOffsetMeters)} m"
                                + $"\tmax slope={Number(road.MaxSlope)} rise/m\tplacement elevation={Range(measured.Elevation)}"
                                + $"\tground height={Range(road.GroundHeight)}\televated height={Range(road.ElevatedHeight)}"
                                + $"\televated composition={measured.Elevated}\ttunnel composition={measured.Tunnel}";
                            if (measurement.Recipe is { } recipe)
                            {
                                measurement.Geometry += $"\tsidewalks={recipe.Sidewalks}\tparking lanes={Count(road.ParkingLanes)}"
                                    + $"\tbike lanes={Count(road.BikeLanes)}\tmedian={recipe.HasMedian}";
                                // Ticket 178: a tram variant must give an edge one tram track per tram direction, with the
                                // recipe's car lanes and width, in the composition the game builds for every tram upgrade the
                                // import can give its pieces (RoadSubmissionSystem.TramUpgradeFlags: the mapped directions on a
                                // two-way road; forward or both on a one-way road), and its plain recipe must be usable.
                                string? plain = recipe.TramOf == null ? null : road.PrefabId.Substring(0, road.PrefabId.IndexOf(':') + 1) + recipe.TramOf;
                                bool tramMatches = true;
                                if (recipe.TramOf != null)
                                {
                                    RoadTramTracks exact = (recipe.TramForward ? RoadTramTracks.Forward : RoadTramTracks.None)
                                        | (recipe.TramBackward ? RoadTramTracks.Backward : RoadTramTracks.None);
                                    var upgrades = new List<(string Name, RoadTramTracks Tram)> { ("without upgrade", RoadTramTracks.None), ("tram " + exact, exact) };
                                    if (recipe.BackwardLanes == 0) upgrades.Add(("tram " + RoadTramTracks.Both, RoadTramTracks.Both));
                                    foreach ((string name, RoadTramTracks tram) in upgrades)
                                    {
                                        var edge = inspector.MeasureEdgeComposition(measurement.Prefab, RoadSubmissionSystem.TramUpgradeFlags(tram),
                                            subsections, sectionPieces, pieceData, vertexMatch);
                                        if (edge is { } e)
                                            measurement.Geometry += $"\tedge composition {name}: car lanes={e.CarForward}+{e.CarBackward}"
                                                + $"\ttram tracks={e.TramForward}+{e.TramBackward}\twidth={Number(e.Width)} m\t{e.Detail}";
                                        else measurement.Geometry += $"\tedge composition {name}: unavailable";
                                        if (tram != RoadTramTracks.None && (edge is not { } m
                                            || !recipe.MatchesTramComposition(m.CarForward, m.CarBackward, m.TramForward, m.TramBackward, m.Width)))
                                            tramMatches = false;
                                    }
                                }
                                if (!recipe.Matches(road))
                                    measurement.Error = "ground width, lanes, direction or placeability did not match the recipe";
                                else if (!tramMatches)
                                    measurement.Error = "the edge composition's tram tracks, car lanes or width did not match the recipe";
                                else if (plain != null && !_roadBuilderTypes.ContainsKey(plain))
                                    measurement.Error = "its recipe without tram tracks is unusable";
                                else
                                {
                                    var custom = new RoadType(road.PrefabId, road.WidthMeters, road.ForwardLanes, road.BackwardLanes,
                                        road.OneWay, road.Highway, road.BuildsOnGround, road.UpgradeOnly, road.BusLanes, road.TramLanes,
                                        road.BikeLanes, road.ParkingLanes, road.MinimumEdgeLengthMeters, road.GroundHeight, road.ElevatedHeight,
                                        road.TramTracks, road.Upgrades, road.NodeOffsetMeters, road.MaxSlope, isRoadBuilder: true,
                                        sidewalks: recipe.Sidewalks, hasMedian: recipe.HasMedian, supportsElevated: measured.Elevated, supportsTunnel: measured.Tunnel,
                                        builtInTramForward: recipe.TramForward, builtInTramBackward: recipe.TramBackward, tramVariantOf: plain);
                                    _roadBuilderTypes.Add(custom.PrefabId, (custom, measurement.Prefab, recipe.Name));
                                }
                            }
                        }
                        else if (timedOut) measurement.Error = "initialized prefab geometry unavailable";
                    }
                    catch (Exception ex) { measurement.Error = FirstLine(ex); }
                }

                if (_roadBuilderMeasurements.Any(m => m.Geometry == null && m.Error == null)) return false;

                string[] lines = _roadBuilderMeasurements.Select(m => m.Line).ToArray();
                foreach (string line in lines) ImportLog.Write("Road Builder measurement: " + line);
                Directory.CreateDirectory(_reportFolder);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
                string path = Path.Combine(_reportFolder, "road-builder-types-" + stamp + ".txt");
                File.WriteAllLines(path, lines, new UTF8Encoding(false));
                _roadBuilderCataloguePath = Path.Combine(_reportFolder, "road-builder-catalogue-" + stamp + ".txt");
            }
            catch (Exception ex)
            {
                _roadBuilderTypes.Clear();
                DisableRoadBuilder(FirstLine(ex));
            }
            ClearRoadBuilderProbe();
            return true;
        }

        private void DisableRoadBuilder(string reason)
        {
            ImportLog.Write("Road Builder disabled for this session: " + reason + ". The Import uses the game's own roads.");
            _roadBuilderFailed = true;
            CheckRoadBuilder();
        }

        private void ClearRoadBuilderProbe()
        {
            _roadBuilderProbe = null;
            _roadBuilderTimer = null;
            _roadBuilderMeasurements = null;
        }

        internal bool TryGetRoadBuilderPrefab(string id, out PrefabBase prefab)
        {
            bool found = _roadBuilderTypes.TryGetValue(id, out var type);
            prefab = type.Prefab;
            return found && prefab != null;
        }

        /// <summary>The Roads notes about Road Builder: none unless this Import asked for its types.</summary>
        private ImportReport ReportRoadBuilderUsage(ImportReport report)
        {
            if (_roadBuilderTypes.Count == 0)
                return _roadBuilderChosen ? report.WithNote(Layer.Roads, PanelTexts.RoadBuilderNotUsed) : report;
            try
            {
                // Import starts on an empty map. Count the edges actually present after placement,
                // including forced and partial Imports, and excluding pieces retried as vanilla.
                var registry = World.GetExistingSystemManaged<PrefabSystem>();
                var names = new Dictionary<Entity, string>();
                foreach (var type in _roadBuilderTypes.Values)
                    if (registry.TryGetEntity(type.Prefab, out Entity entity)) names[entity] = type.Name;
                var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
                using var edges = _existingEdges.ToEntityArray(Allocator.Temp);
                foreach (Entity edge in edges)
                {
                    if (!EntityManager.HasComponent<PrefabRef>(edge)
                        || !names.TryGetValue(EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab, out string name)) continue;
                    counts.TryGetValue(name, out int count);
                    counts[name] = count + 1;
                }
                report = report.WithNote(Layer.Roads, PanelTexts.RoadBuilderPiecesBuilt(counts.Select(c => (c.Key, c.Value))));
                if (counts.Count > 0)
                    report = report.WithNote(Layer.Roads, PanelTexts.RoadBuilderNeededToLoad);
            }
            catch (Exception ex)
            {
                ImportLog.Write("Road Builder road count failed: " + FirstLine(ex));
                report = report.WithNote(Layer.Roads, PanelTexts.RoadBuilderCountFailed);
            }
            return report;
        }

        private static string FirstLine(Exception error) => error.GetBaseException().Message.Split('\n')[0].Trim();
        private static string Number(double? value) => value?.ToString("0.###", CultureInfo.InvariantCulture) ?? "unknown";
        private static string Range(HeightRange? range) => range is { } bounds ? Number(bounds.Min) + " to " + Number(bounds.Max) + " m" : "unknown";

        private sealed class RoadBuilderMeasurement
        {
            public RoadBuilderMeasurement(string name, RoadBuilderRecipe? recipe) { Name = name; Recipe = recipe; }
            public string Name { get; }
            public RoadBuilderRecipe? Recipe { get; }
            public PrefabBase? Prefab { get; set; }
            public string? Geometry { get; set; }
            public string? Error { get; set; }
            public string Line => Name + (Recipe is { } recipe ? "\ttarget=" + Number(recipe.TargetWidthMeters) + " m\t" + (Error == null ? "usable" : "unusable") : "\tvanilla")
                + (Geometry == null ? string.Empty : "\t" + Geometry) + (Error == null ? string.Empty : "\t" + Error);
        }
    }
}
