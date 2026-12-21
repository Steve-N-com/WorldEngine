using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Colossal.UI.Binding;
using Game.Simulation;
using Game.UI;
using Unity.Entities;
using UnityEngine;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.Bridge;
using WorldEngine.Mod.UI;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// Runs an Import: asks Core for the plan on a background task, then applies it Layer by Layer
    /// across frames. A Layer that throws while being applied is reported as not applied and the
    /// next Layer runs. Cancel stops planning at once and applying at the next frame boundary. The
    /// Import report is shown in the panel and saved to a file. Makes no planning decisions.
    /// </summary>
    public sealed partial class ImportSystem : UISystemBase
    {
        private enum Step { Idle, Planning, Applying }

        private bool _editorMap;
        private DateTime _menuRequestUntil;
        private bool _loadingNewMap;
        private bool _startOnNextUpdate;

        /// <summary>Frames between the heightmap write and the sea refill, so the terrain has taken the new heights.</summary>
        private const int SeaRefillDelayFrames = 3;

        /// <summary>The panel: what it shows is decided in Core from <see cref="_panel"/>; the interface draws the JSON.</summary>
        private ValueBinding<string> _panelJson = null!;
        private readonly PanelInput _panel = new PanelInput();
        private readonly PanelModel _panelModel = new PanelModel();
        private TerrainHeightmapWriter _terrainWriter = null!;
        private SeaWriter _seaWriter = null!;
        private WaterSourceWriter _inlandWriter = null!;
        private BeforeModificationRunner _runner = null!;
        private string _cacheFolder = string.Empty;
        private string _reportFolder = string.Empty;
        private Smoothing _smoothing = PanelDefaults.Smoothing;
        private RoadClasses _roadClasses = PanelDefaults.RoadClasses;
        private readonly HashSet<Layer> _selected = new HashSet<Layer>(PanelDefaults.Layers);

        private Step _step = Step.Idle;
        private ImportRequest? _request;
        private CancellationTokenSource? _cancel;
        private Task<ImportResult>? _planning;
        private ImportReport? _report;
        private bool _roadCensus;
        private List<LayerApply> _applies = new List<LayerApply>();
        private int _applyIndex;
        private bool _applyStarted;
        private bool _stopping;
        /// <summary>A Cancel came during the check of built roads, which stops at its next safe point.</summary>
        private bool _stoppingCheck;
        private Layer? _stoppedLayer;
        private readonly List<Layer> _applied = new List<Layer>();
        /// <summary>The selected Layers that could not be planned or failed on the map; the panel names them (ticket #85).</summary>
        private readonly List<LayerProblem> _problems = new List<LayerProblem>();
        private volatile int _planningRoadCount;
        private volatile string _latestProgress = string.Empty;
        private EntityQuery _existingEdges;
        private EntityQuery _existingTrees;
        private EntityQuery _existingBuildings;
        private readonly System.Diagnostics.Stopwatch _layerTimer = new System.Diagnostics.Stopwatch();
        private long _lastImportFrame;
        private readonly System.Diagnostics.Stopwatch _importTimer = new System.Diagnostics.Stopwatch();
        private readonly Dictionary<Layer, TimeSpan> _applyTiming = new Dictionary<Layer, TimeSpan>();
        private ImportPlanningTiming? _planningTiming;
        private int _layerFrames;

        protected override void OnCreate()
        {
            base.OnCreate();
            _cacheFolder = Path.Combine(Application.persistentDataPath, "WorldEngine", "cache");
            _reportFolder = Path.Combine(Application.persistentDataPath, "WorldEngine", "reports");
            _terrainWriter = new TerrainHeightmapWriter(World);
            _seaWriter = new SeaWriter(World);
            _inlandWriter = new WaterSourceWriter(World);
            _runner = World.GetOrCreateSystemManaged<BeforeModificationRunner>();
            _existingEdges = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Net.Edge>() },
                None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() }
            });
            _existingTrees = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Objects.Tree>() },
                None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() }
            });
            _existingBuildings = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Buildings.Building>() },
                None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() }
            });
            // The whole panel as one JSON string (PanelView.ToJson), pushed when it changes.
            AddBinding(_panelJson = new ValueBinding<string>(WorldEnginePanelSystem.BindingGroup, "panel", string.Empty));
            // The place and Scale the next Import, the place check and Go to use. Typed coordinates have no name.
            AddBinding(new TriggerBinding<string>(WorldEnginePanelSystem.BindingGroup, "setLatitude", text => PanelModel.EditCoordinates(_panel, text ?? string.Empty, _panel.Longitude)));
            AddBinding(new TriggerBinding<string>(WorldEnginePanelSystem.BindingGroup, "setLongitude", text => PanelModel.EditCoordinates(_panel, _panel.Latitude, text ?? string.Empty)));
            // A place picked from the search: "latitude|longitude|name".
            AddBinding(new TriggerBinding<string>(WorldEnginePanelSystem.BindingGroup, "setPlace", SetPlace));
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "scaleDown", () => StepScale(-1)));
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "scaleUp", () => StepScale(1)));
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "import", () =>
            {
                if (_editorMap) StartImport(PanelModel.ImportPayload(_panel));
            }));
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "newMap", RequestNewMap));
            // Cancel asks first (the panel model words the question); Stop cancels, Keep generating closes the question.
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "askCancel", () => _panel.ConfirmingCancel = _step != Step.Idle));
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "confirmCancel", CancelImport));
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "keepImporting", () => _panel.ConfirmingCancel = false));
            // The finished screen: the folder holding the saved report, and the known-limits fold.
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "openReportFolder", OpenReportFolder));
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "toggleKnownLimits", () => _panel.KnownLimitsOpen = !_panel.KnownLimitsOpen));
            // The panel's state: the Advanced fold, and Back from finished to choosing a place.
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "toggleAdvanced", () => _panel.AdvancedOpen = !_panel.AdvancedOpen));
            AddBinding(new TriggerBinding(WorldEnginePanelSystem.BindingGroup, "back", BackToPlace));
            _panel.ModVersion = Mod.Version;
            // Smoothing setting: "Off", "Light" or "Strong".
            AddBinding(new TriggerBinding<string>(WorldEnginePanelSystem.BindingGroup, "setSmoothing", SetSmoothing));
            // Road classes: "All", or "Highways", "Arterials", "Collectors" or "Local" to put it in or take it out of the combination.
            AddBinding(new TriggerBinding<string>(WorldEnginePanelSystem.BindingGroup, "toggleRoadClass", ToggleRoadClass));
            // Payload of setLayer: "Water|true".
            AddBinding(new TriggerBinding<string>(WorldEnginePanelSystem.BindingGroup, "setLayer", SetLayer));
            CreateDetailLevelBindings();
            CreateForceShapeBindings();
            CreateRoadBuilderBindings();
            CreateTreeBindings();
            CreateGoToBindings();
            CreatePlaceCheckBindings();
            CreateSettingsBindings();
            CreateProblemReportBindings();
            LoadSettings();
            LoadRates();
        }

        private void ToggleRoadClass(string chip) => _roadClasses = RoadClassChoice.Toggle(_roadClasses, chip ?? string.Empty);

        private void SetSmoothing(string value)
        {
            if (!Enum.TryParse(value, out Smoothing smoothing) || !Enum.IsDefined(typeof(Smoothing), smoothing)) return;
            _smoothing = smoothing;
        }

        private void SetLayer(string payload)
        {
            string[] parts = (payload ?? string.Empty).Split('|');
            if (_step != Step.Idle || parts.Length != 2 || !Enum.TryParse(parts[0], out Layer layer) || !ImportPlan.ApplyOrder.Contains(layer)) return;
            if (parts[1] == "true") _selected.Add(layer); else _selected.Remove(layer);
        }

        private void StepScale(int direction)
        {
            if (_step != Step.Idle) return;
            _panel.ScalePercent = PanelModel.StepScale(_panel.ScalePercent, direction);
        }

        /// <summary>The place picked from the search, or typed in it as coordinates ("latitude|longitude|name"); only while choosing.</summary>
        internal void SetPlace(string payload)
        {
            if (_step != Step.Idle || _panel.End != ImportEnd.None) return;
            if (!PanelModel.SetPlace(_panel, payload)) Mod.Log.Warn("WorldEngine: the picked place could not be read: " + payload);
        }

        /// <summary>Finished: back to choosing a place. The saved report stays where it was saved.</summary>
        private void BackToPlace()
        {
            if (_step != Step.Idle) return;
            ForgetLastImport();
        }

        /// <summary>The last Import's ending, report and problem report leave the panel (Back, and the next Import's start).</summary>
        private void ForgetLastImport()
        {
            ForgetProblemReport();
            PanelModel.ForgetLastImport(_panel);
        }

        /// <summary>Opens the saved report's folder in the system's file browser (Unity's Application.OpenURL with a file URI).</summary>
        private void OpenReportFolder()
        {
            string folder = _panel.ReportFolder;
            if (folder.Length == 0 || !Directory.Exists(folder)) return;
            try
            {
                Application.OpenURL(new Uri(folder).AbsoluteUri);
            }
            catch (Exception ex)
            {
                Mod.Log.Warn("WorldEngine could not open the report folder " + folder + ": " + ex.Message);
            }
        }

        private DateTime _nextContentCheck;

        /// <summary>Copies the settings into the panel input and pushes the panel's JSON when it changed; once a frame.</summary>
        private void PublishPanel()
        {
            // The test StartImport refuses a second Import by, sampled while idle so Generate is disabled beforehand.
            if (_step == Step.Idle && DateTime.UtcNow >= _nextContentCheck)
            {
                _nextContentCheck = DateTime.UtcNow.AddSeconds(0.5);
                _panel.MapHasContent = !_existingEdges.IsEmpty || !_existingTrees.IsEmpty || !_existingBuildings.IsEmpty;
            }
            _panel.Busy = _step != Step.Idle;
            _panel.CancelRequested = _cancel?.IsCancellationRequested == true;
            _panel.Layers = _selected;
            _panel.DetailLevel = _detailLevel;
            _panel.ForceInvalidShape = _forceInvalidShape;
            _panel.WantRoadBuilder = _wantRoadBuilder;
            _panel.TreeDensity = _treeDensity;
            _panel.Smoothing = _smoothing;
            _panel.RoadClasses = _roadClasses;
            _panel.RecheckBuiltRoads = _recheckBuiltRoads;
            _panel.DiagnosticTables = _diagnosticTables;
            _panel.ParkingLots = _step == Step.Idle ? _wantParkingLots : ParkingRequested;
            _panel.MapSizeMetres = PlayableWidth();
            _panel.Elapsed = _importTimer.Elapsed;
            // The time left needs when each step began (ticket #93).
            if (_panel.Busy) _panel.Times.Observe(_panel.Step, _panel.Elapsed);
            string json;
            try
            {
                json = _panelModel.View(_panel).ToJson();
                _panelFailed = false;
            }
            catch (Exception ex)
            {
                // The panel keeps its last good view; the failure is logged once until a view succeeds again.
                if (!_panelFailed) Mod.Log.Error("WorldEngine could not make the panel view: " + ex);
                _panelFailed = true;
                json = _panelJson.value;
            }
            if (_panelJson.value != json) _panelJson.Update(json);
            SaveSettingsWhenChanged();
        }

        private bool _panelFailed;

        private void CancelImport()
        {
            _panel.ConfirmingCancel = false;
            if (_step == Step.Idle || _cancel == null || _cancel.IsCancellationRequested) return;
            // The panel says it is stopping (PanelTexts.Stopping) from the cancelled token.
            _cancel.Cancel();
        }

        protected override void OnUpdate()
        {
            base.OnUpdate();
            if (_startOnNextUpdate)
            {
                _startOnNextUpdate = false;
                if (_editorMap && Game.SceneFlow.GameManager.instance.gameMode == Game.GameMode.Editor)
                    StartImport(PanelModel.ImportPayload(_panel));
            }
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_lastImportFrame != 0)
            {
                double seconds = (double)(now - _lastImportFrame) / System.Diagnostics.Stopwatch.Frequency;
                if (seconds >= 3d) ImportLog.Write("Slow Import frame during " + _panel.Step + ": " + seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            }
            _lastImportFrame = _step == Step.Idle ? 0 : now;
            _inlandWriter.Settle();
            StepWaterWatch();
            StepPlaceCheck();
            StepGoToSearch();
            StepProblemReport();
            if (_step != Step.Idle && _inlandWriter.Unpause()) ImportLog.Write("the game was paused during the Import; set running at normal speed");
            KeepActiveTools();
            StepImport();
            PublishPanel();
        }

        /// <summary>Hands the active tool back to whichever of the Import's tools is working (Photo Mode or another editor tool may have taken it).</summary>
        private void KeepActiveTools()
        {
            if (_step == Step.Idle) return;
            _roads?.KeepActiveTool();
            _paths?.KeepActiveTool();
            _roundabouts?.KeepActiveTool();
            _culDeSacs?.KeepActiveTool();
            _traffic?.KeepActiveTool();
            _upgrades?.KeepActiveTool();
            _transitStops?.KeepActiveTool();
            _recheck?.KeepActiveTool();
        }

        private void StepImport()
        {
            switch (_step)
            {
                case Step.Idle:
                    if (DateTime.UtcNow >= _nextRoadBuilderCheck) CheckRoadBuilder();
                    return;

                case Step.Planning:
                    if (_planning == null)
                    {
                        if (_cancel!.IsCancellationRequested)
                        {
                            End(ImportEnd.CancelledBeforePlanning, null);
                            return;
                        }
                        if (!StepRoadBuilderProbe())
                        {
                            ShowProgress(PanelTexts.PreparingRoadBuilder);
                            return;
                        }
                        StartPlanning(_request!, _cancel.Token);
                    }
                    if (!_cancel!.IsCancellationRequested) ShowProgress(_latestProgress);
                    if (_panel.Work == null && _planningRoadCount > 0)
                        _panel.Work = WorkUnits.FromRoadCount(_planningRoadCount, _request!.Scale, _request.MapSizeMetres);
                    if (!_planning!.IsCompleted) return;
                    if (_planning.IsCanceled || _planning.Exception?.GetBaseException() is OperationCanceledException)
                    {
                        End(ImportEnd.CancelledWhilePlanning, null);
                        return;
                    }
                    if (_planning.Status != TaskStatus.RanToCompletion)
                    {
                        Exception? error = _planning.Exception?.GetBaseException();
                        Mod.Log.Error("WorldEngine Import planning failed: " + error);
                        End(ImportEnd.PlanningFailed, null, error?.Message ?? PanelTexts.UnknownError);
                        return;
                    }
                    ImportResult result = _planning.Result;
                    _planning = null;
                    _report = result.Report;
                    _planningTiming = result.Timing;
                    // A failed download or Layer is named in the panel while the rest is applied.
                    AddProblems(ImportSteps.NotPlanned(_request!.Layers, result.Plan, result.Report));
                    UsePlanForEstimate(result.Plan, _importTimer.Elapsed);
                    UseGoToTargets(_request!, result.Plan.GoToTargets, result.Plan.Roads);
                    _startTilesWater = _request!.Includes(Layer.Water) ? result.Plan.Water : null;
                    // Core owns the apply order (tested there); a stable sort keeps any Layer it does not list in place.
                    _applies = ApplySteps(result.Plan).OrderBy(a => ImportPlan.ApplyOrder.Contains(a.Layer) ? ImportPlan.ApplyOrder.ToList().IndexOf(a.Layer) : int.MaxValue).ToList();
                    if (result.Plan.RoadNames != null) RememberRoadsBeforeImport();
                    // The terrain kept for paths and tracks belongs to one Import.
                    World.GetOrCreateSystemManaged<Bridge.PermanentRoadSystem>().ForgetTerrain();
                    _alongPlan = result.Plan;
                    _applyIndex = 0;
                    _applyStarted = false;
                    _stopping = false;
                    _stoppedLayer = null;
                    _applied.Clear();
                    _recheckDone = false;
                    _stoppingCheck = false;
                    _step = Step.Applying;
                    return;

                case Step.Applying:
                    if (_cancel!.IsCancellationRequested && !_stopping && !_stoppingCheck)
                    {
                        // Every Layer is built and the check of built roads runs: it stops at its next safe
                        // point and its count so far is shown on the Stopped screen (ticket #94).
                        if (_applyIndex >= _applies.Count && _recheckStarted) _stoppingCheck = true;
                        else
                        {
                            LayerApply? current = _applyIndex < _applies.Count ? _applies[_applyIndex] : null;
                            if (current?.Stop == null || !_applyStarted || !current.Stop())
                            {
                                FinishCancelled();
                                return;
                            }
                            // The current Layer stops at its own safe point and reports the rest; then the Import ends.
                            _stopping = true;
                        }
                    }
                    if (_stopping && !_applyStarted)
                    {
                        FinishCancelled();
                        return;
                    }
                    if (_stoppingCheck)
                    {
                        if (StepRoadRecheck()) FinishCancelled();
                        return;
                    }
                    if (_applyIndex >= _applies.Count)
                    {
                        if (!StepParking()) return;
                        // The panel's last steps: the water check, then the road warnings and the check of built roads (its own step only when switched on).
                        if (_request!.Includes(Layer.Water)) ShowStep(ImportStep.WaterCheck);
                        if (!StepWaterCheck()) return;
                        if (_request.Includes(Layer.Roads) && _recheckBuiltRoads) ShowStep(ImportStep.RoadCheck);
                        if (!StepRoadWarnings() || !StepRoadRecheck()) return;
                        ExtendStartTiles();
                        if (_editorMap && ImportExperiments.SignBuilderSurvivalPoint is Unity.Mathematics.float2 signPoint)
                            SignBuilderSurvival.Place(World, signPoint);
                        End(ImportEnd.Finished, _report);
                        return;
                    }
                    ApplyFrame(_applies[_applyIndex]);
                    return;
            }
        }

        /// <summary>
        /// The Layers to apply, in Import order. Each one's step runs once per frame until it
        /// returns true. A new Layer adds one line here; the loop gives it skip-on-failure and
        /// cancel. On Cancel a Layer without a stop action is abandoned between frames; one with a
        /// stop action is asked to stop and stepped until it is done.
        /// </summary>
        /// <summary>The road joints the Layers after the roads go to; the road builder leaves them in place.</summary>
        private static void KeepJointsInUse(ImportPlan plan)
        {
            var joints = Bridge.PermanentRoadSystem.KeptJoints;
            var places = Bridge.PermanentRoadSystem.KeptPlaces;
            joints.Clear(); places.Clear();
            void Place(RoadPoint p) => places.Add(((long)Math.Round(p.X * 100d), (long)Math.Round(p.Z * 100d)));
            if (plan.TrafficControl != null)
            {
                foreach (var j in plan.TrafficControl.Junctions) joints.Add(j.Endpoint);
                foreach (var c in plan.TrafficControl.Crosswalks.Approaches) joints.Add(c.Endpoint);
                foreach (var b in plan.TrafficControl.TurnBans) joints.Add(b.Endpoint);
            }
            if (plan.Paths != null)
            {
                foreach (var a in plan.Paths.Attachments) joints.Add(a.Endpoint);
                foreach (RoadSubmission s in plan.Paths.Network.Submissions) { Place(s.Start); Place(s.End); }
            }
            if (plan.Rail != null)
                foreach (RoadSubmission s in plan.Rail.Tracks.Submissions) { Place(s.Start); Place(s.End); }
        }

        private IEnumerable<LayerApply> ApplySteps(ImportPlan plan)
        {
            bool water = _request!.Includes(Layer.Water) && (plan.Water?.HasSea == true || plan.Water?.HasInlandWater == true);
            KeepJointsInUse(plan);
            if (plan.Terrain != null) yield return new LayerApply(Layer.Terrain, () => ApplyTerrain(plan.Terrain, water));
            if (water) yield return new LayerApply(Layer.Water, AfterFrames(SeaRefillDelayFrames, () => ApplySea(plan.Water!)));
            // Ground paint before anything stands on the ground; a Cancel drops the rest of it.
            if (plan.Ground != null) yield return new LayerApply(Layer.Ground, () => ApplyGround(plan.Ground));
            if (plan.Roads != null) yield return new LayerApply(Layer.Roads, () => ApplyRoads(plan.Roads), StopRoads);
            // Junction controls once every road pass is done (the game drops them from new roads).
            if (plan.TrafficControl != null) yield return new LayerApply(Layer.TrafficControl, () => ApplyTrafficControl(plan.TrafficControl, plan.Roads), StopTrafficControl);
            // The game's roundabouts on the junctions the small rings became.
            if (plan.Roundabouts != null) yield return new LayerApply(Layer.Roundabouts, () => ApplyRoundabouts(plan.Roundabouts), StopRoundabouts);
            // Turning circles on road ends once the roads (and their junction controls) are built.
            if (plan.CulDeSacs != null) yield return new LayerApply(Layer.CulDeSacs, () => ApplyCulDeSacs(plan.CulDeSacs), StopCulDeSacs);
            // Tracks after the roads, through the same hand-over; level crossings form where they cross a road.
            if (plan.Rail != null) yield return new LayerApply(Layer.Rail, () => ApplyRail(plan.Rail), StopRail);
            // Walking and cycling paths once the roads and tracks they join are built.
            if (plan.Paths != null) yield return new LayerApply(Layer.Paths, () => ApplyPaths(plan.Paths), StopPaths);
            // The border ends of main roads and lines are read back once both are built.
            if (plan.OutsideConnections != null) yield return new LayerApply(Layer.OutsideConnections, () => ApplyOutsideConnections(plan.OutsideConnections));
            // Bike lanes, street trees and medians once every road edge (split by paths and rail) is final.
            if (plan.RoadUpgrades != null) yield return new LayerApply(Layer.RoadUpgrades, () => ApplyRoadUpgrades(plan.RoadUpgrades, plan.Roads), StopRoadUpgrades);
            // Naming only names roads already built and is short, so a Cancel lets it finish.
            if (plan.RoadNames != null) yield return new LayerApply(Layer.RoadNames, () => ApplyRoadNames(plan.RoadNames), () => true);
            if (plan.Fences != null) yield return new LayerApply(Layer.Fences, () => ApplyFences(plan.Fences), StopFences);
            // Trees come after every network Layer, so they can be kept off them. A Cancel drops the rest.
            if (plan.Trees != null) yield return new LayerApply(Layer.Trees, () => ApplyTrees(plan.Trees));
            // The game counts the planted trees as forest. A Cancel drops the wait for the read-back.
            if (plan.NaturalResources != null) yield return new LayerApply(Layer.NaturalResources, () => ApplyNaturalResources(plan.NaturalResources));
            if (plan.Climate != null) yield return new LayerApply(Layer.Climate, () => ApplyClimate(plan.Climate, plan.Water));
        }

        private WaterPlan? _startTilesWater;

        /// <summary>At the end of an Import, the starting tiles reach planned water (ticket 185); a failure only goes to the log.</summary>
        private void ExtendStartTiles()
        {
            WaterPlan? water = _startTilesWater;
            _startTilesWater = null;
            if (water == null) return;
            try
            {
                string? note = StartTilesWriter.ExtendToWater(World, water);
                if (note != null) _report = _report!.WithNote(Layer.Water, note);
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine starting tiles failed: " + ex);
            }
        }

        private bool ApplyClimate(ClimatePlan plan, WorldEngine.Core.Import.WaterPlan? water)
        {
            ShowProgress(PanelTexts.ClimateProgress);
            _report = _report!.WithFeatureOutcome(Layer.Climate, ClimateWriter.TryWrite(World, plan));
            _report = _report.WithNote(Layer.Climate, MapThemeWriter.TryWrite(World, plan.Centre.LatitudeDegrees, plan.Centre.LongitudeDegrees));
            (double riverShare, double lakeShare) = WorldEngine.Core.Import.WaterLook.Shares(water);
            string basis = " (climate " + plan.KoppenClass + (water?.HasSea == true ? ", sea" : ", no sea") + ", rivers "
                + (riverShare * 100d).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "% and lakes "
                + (lakeShare * 100d).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "% of the map)";
            string? look = WorldEngine.Core.Import.WaterLook.Trial
                ?? (WorldEngine.Core.Import.WaterLook.Enabled ? WorldEngine.Core.Import.WaterLook.Choose(plan.KoppenClass, water?.HasSea == true, riverShare, lakeShare) : null);
            if (look == "tropical") _report = _report.WithNote(Layer.Climate, WaterLookWriter.TryWrite(World, WorldEngine.Core.Import.WaterLook.Tropical) + basis);
            else if (look == "fjord") _report = _report.WithNote(Layer.Climate, WaterLookWriter.TryWrite(World, WorldEngine.Core.Import.WaterLook.Cold) + basis);
            else if (WorldEngine.Core.Import.WaterLook.TrialValues(look) is WorldEngine.Core.Import.WaterLookValues values)
                _report = _report.WithNote(Layer.Climate, WaterLookWriter.TryWriteTrial(World, look!, values) + basis);
            else if (WorldEngine.Core.Import.WaterLook.Enabled) _report = _report.WithNote(Layer.Climate, "Water look: the map's own" + basis);
            if (plan.WindFromDegrees is double windFrom) _report = _report.WithNote(Layer.Climate, WindWriter.TryWrite(World, windFrom));
            return true;
        }

        private void ApplyFrame(LayerApply apply)
        {
            bool done;
            // A Layer that already ran a frame (trees in batches, roads) may be partly on the map.
            bool partly = _applyStarted;
            _applyStarted = true;
            if (!partly)
            {
                ShowStep(ImportSteps.Of(apply.Layer));
                _layerFrames = 0;
                _layerTimer.Restart();
                ImportLog.Write("apply " + apply.Layer + " start; cull list " + ImportLog.CullList(World));
            }
            _layerFrames++;
            try
            {
                done = apply.Step();
            }
            catch (OperationCanceledException)
            {
                _cancel!.Cancel();
                return;
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine " + apply.Layer + " apply failed: " + ex);
                ImportLog.Write("apply " + apply.Layer + " end: failed after " + _layerFrames + " frame(s), " + _layerTimer.ElapsedMilliseconds + " ms: " + ex.Message);
                _report = _report!.WithLayerNotApplied(apply.Layer, ex.Message + (partly ? "; part of it may be on the map" : string.Empty));
                AddProblems(new[] { new LayerProblem(apply.Layer, ex.Message, whilePlanning: false) });
                NextLayer();
                return;
            }
            if (!done) return;
            ImportLog.Write("apply " + apply.Layer + " end: done after " + _layerFrames + " frame(s), " + _layerTimer.ElapsedMilliseconds + " ms; cull list " + ImportLog.CullList(World));
            if (apply.Layer != Layer.Climate || _report!.Layers.Single(l => l.Layer == Layer.Climate).Approximated != 0)
                _applied.Add(apply.Layer);
            if (_stopping) _stoppedLayer = apply.Layer;
            NextLayer();
        }

        private void NextLayer()
        {
            _applyTiming[_applies[_applyIndex].Layer] = _layerTimer.Elapsed;
            _applyIndex++;
            _applyStarted = false;
        }

        /// <summary>
        /// A map is about to load (GameSystemBase.OnGamePreload, verified in 1.6.4f1) while an Import
        /// runs: it belongs to the map being left, so it ends now and every setting it changed is
        /// put back. The same happens when the mod is shut down (OnDestroy).
        /// </summary>
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            _editorMap = mode == Game.GameMode.Editor;
            Abandon(ImportEnd.AbandonedMapUnloaded);
            // Each map starts clean (spec #82, story 29): no place, Scale 100%, nothing of the last Import.
            ForgetLastImport();
            _startOnNextUpdate = false;
            _loadingNewMap = _editorMap && purpose == Colossal.Serialization.Entities.Purpose.NewMap
                && DateTime.UtcNow < _menuRequestUntil;
            _menuRequestUntil = default;
            if (!_loadingNewMap) PanelModel.NewMap(_panel);
        }

        // Only an explicit Generate from the main menu may carry a selection across one
        // fresh editor load. Loading an existing map or a city always clears the request.
        private void RequestNewMap()
        {
            var manager = Game.SceneFlow.GameManager.instance;
            if (manager.gameMode != Game.GameMode.MainMenu || manager.isGameLoading
                || _step != Step.Idle || !PanelModel.HasPlace(_panel) || _selected.Count == 0
                || DateTime.UtcNow < _menuRequestUntil) return;
            var menu = World.GetExistingSystemManaged<Game.UI.Menu.MenuUISystem>();
            if (menu == null) return;
            _menuRequestUntil = DateTime.UtcNow.AddSeconds(15);
            try { menu.SafeStartEditor(); }
            catch (Exception ex)
            {
                _menuRequestUntil = default;
                Mod.Log.Warn("Could not open a new editor map: " + ex.Message);
            }
        }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            _startOnNextUpdate = _loadingNewMap && mode == Game.GameMode.Editor
                && purpose == Colossal.Serialization.Entities.Purpose.NewMap;
            // A Generate from the main menu carries its choice through the fresh editor load.
            if (_editorMap && !_startOnNextUpdate) _panel.LeftHandTraffic = CityConfig.leftHandTraffic;
            _loadingNewMap = false;
        }

        protected override void OnDestroy()
        {
            try { Abandon(ImportEnd.AbandonedShutDown); }
            catch (Exception ex) { Mod.Log.Error("WorldEngine could not abandon the Import: " + ex); }
            base.OnDestroy();
        }

        private void Abandon(ImportEnd end)
        {
            // Settings changed for the Import come back whether or not one is running.
            CancelPlaceCheck();
            _checkSchedule.Forget();
            _inlandWriter?.StopSettling();
            _runner?.Clear();
            _waterCheckPlan = null;
            _waterWatchPlan = null;
            ForgetGoTo();
            _roads?.Abandon("the map was unloaded");
            _paths?.Abandon("the map was unloaded");
            _pathsStarted = false;
            _traffic?.Abandon("the map was unloaded");
            _trafficStarted = false;
            _upgrades?.Abandon("the map was unloaded");
            _upgradesStarted = false;
            _culDeSacs?.Abandon("the map was unloaded");
            _culDeSacsStarted = false;
            RailDone();
            _roundabouts?.Abandon("the map was unloaded");
            _roundaboutsStarted = false;
            _naming?.Abandon();
            _namingStarted = false;
            if (_fencesStarted) _permanentRoads?.Abandon();
            _fencesStarted = false;
            _edgesBeforeFences = null;
            _plantingPlan = null;
            ForgetGround();
            ForgetNaturalResources();
            if (_step == Step.Idle) return;
            _cancel?.Cancel();
            if (_step == Step.Applying && _report != null)
            {
                for (int i = _applyIndex; i < _applies.Count; i++)
                    _report = _report.WithLayerNotApplied(_applies[i].Layer, i == _applyIndex && _applyStarted
                        ? "the Import was abandoned while this Layer was being applied"
                        : "the Import was abandoned before this Layer was applied");
            }
            Mod.Log.Warn("WorldEngine: " + PanelTexts.ReportEndLine(end, string.Empty));
            End(end, _step == Step.Applying ? _report : null);
        }

        private void FinishCancelled()
        {
            for (int i = _applyIndex; i < _applies.Count; i++)
            {
                bool partly = i == _applyIndex && _applyStarted;
                _report = _report!.WithLayerNotApplied(_applies[i].Layer, partly
                    ? "the Import was cancelled while this Layer was being applied; part of it may be on the map"
                    : "the Import was cancelled before this Layer was applied");
            }
            End(ImportEnd.Cancelled, _report, PanelTexts.AppliedLayers(_applied, _stoppedLayer));
        }

        private bool ApplyTerrain(TerrainPlan terrain, bool sea)
        {
            ShowProgress(PanelTexts.WritingHeightsProgress);
            // The old map's water would otherwise run over the new ground.
            if (sea) _seaWriter.ClearWater();
            _terrainWriter.Apply(terrain);
            if (terrain.Surroundings != null)
            {
                try
                {
                    _terrainWriter.ApplySurroundings(terrain.Surroundings);
                }
                catch (Exception ex)
                {
                    Mod.Log.Error("WorldEngine surroundings apply failed: " + ex);
                    _report = _report!.WithFeatureNotApplied(Layer.Terrain, SurroundingsPlan.ReportFeature, ex.Message)
                        .WithFeatureNotApplied(Layer.Terrain, SurroundingsPlan.SeaFloorReportFeature, ex.Message);
                }
            }
            return true;
        }

        private bool ApplySea(WaterPlan water)
        {
            ShowProgress(PanelTexts.FillingWaterProgress);
            if (_seaWriter.UsesLegacyWater)
                Mod.Log.Warn("WorldEngine: this map uses the old water sources; the sea may not fill as planned.");
            if (water.HasInlandWater) ApplyInlandWater(water);
            _seaWriter.RefillSea();
            PlanWaterCheck(water);
            return true;
        }

        /// <summary>Lakes, rivers and canals: their sources, then their water placed directly.</summary>
        private void ApplyInlandWater(WaterPlan water)
        {
            if (_inlandWriter.UsesLegacyWater)
            {
                // Old-style sources behave differently: the beds stay carved but are not filled.
                Mod.Log.Warn("WorldEngine: this map uses the old water sources; lakes and rivers were carved but not filled.");
                foreach (WaterBody body in water.Bodies)
                    if (body.Kind != WaterBodyKind.Sea)
                        _report = _report!.WithFeatureNotApplied(Layer.Water, body.Feature,
                            "this map uses the old water sources, which the planned sources cannot drive; the bed is carved but not filled");
                return;
            }
            int sources = _inlandWriter.ReplaceSources(water);
            try
            {
                int cells = _inlandWriter.SeedWater(water);
                Mod.Log.Info("WorldEngine: " + sources + " water source(s); water placed directly in " + cells + " cells.");
            }
            catch (Exception ex)
            {
                // The sources still fill everything, only slowly.
                Mod.Log.Warn("WorldEngine: could not place the water directly, the sources will fill it: " + ex.Message);
            }
            _inlandWriter.StartSettling();
        }

        /// <summary>A step that waits the given number of frames, then runs <paramref name="step"/>.</summary>
        private static Func<bool> AfterFrames(int frames, Func<bool> step)
        {
            int left = frames;
            return () => left-- > 0 ? false : step();
        }

        private void StartImport(string payload)
        {
            // A running place check does not hold Generate back; it is cancelled when the Import starts.
            if (_step != Step.Idle) return;
            string[] parts = (payload ?? string.Empty).Split('|');
            if ((parts.Length != 2 && parts.Length != 3)
                || !double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double latitude)
                || !double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double longitude)
                || latitude < -90 || latitude > 90 || longitude < -180 || longitude > 180)
            {
                Refuse(ImportRefusal.BadCoordinates);
                return;
            }

            double scale = 1d;
            if (parts.Length == 3 && !double.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out scale))
            {
                Refuse(ImportRefusal.ScaleNotANumber);
                return;
            }

            float mapSize = PlayableWidth();
            if (mapSize <= 0)
            {
                Refuse(ImportRefusal.NoMapSize);
                return;
            }

            if (_selected.Count == 0)
            {
                Refuse(ImportRefusal.NoLayer);
                return;
            }

            int edges = _existingEdges.CalculateEntityCount(), trees = _existingTrees.CalculateEntityCount();
            int buildings = _existingBuildings.CalculateEntityCount();
            if (edges > 0 || trees > 0 || buildings > 0)
            {
                Mod.Log.Warn("WorldEngine Import not started: the map already has " + edges + " net edge(s), " + trees + " tree(s) and " + buildings + " building(s).");
                Refuse(ImportRefusal.MapNotEmpty);
                return;
            }

            ImportRequest request;
            try
            {
                request = new ImportRequest(latitude, longitude, _selected.ToArray(), mapSize, scale,
                    surroundingsSizeMetres: _terrainWriter.SurroundingsSizeMetres(), smoothing: _smoothing)
                {
                    DetailLevel = _detailLevel,
                    RoadClasses = _roadClasses,
                    LeftHandTraffic = _panel.LeftHandTraffic,
                    ForceInvalidShape = _forceInvalidShape,
                    TreeDensity = _treeDensity,
                    PreviewMappedGroundPaint = _panel.MappedGroundPaint,
                    PreviewBathymetry = _panel.RealSeaFloor,
                    TreeSpecies = _selected.Contains(Layer.Trees) ? ReadTreeSpecies(latitude) : null,
                    SeaLevelMetres = _seaWriter.SeaLevel,
                    ResourceCellsPerSide = GameResourceCells(),
                    // Timing lines of the plan (each Layer's planning, the road download) go to the progress log.
                    Log = ImportLog.Write
                };
            }
            catch (ArgumentOutOfRangeException ex)
            {
                Refuse(ImportRefusal.OutOfRange, ex.Message.Split('\n')[0].Trim());
                return;
            }
            ImportLog.StartImport();
            _roadCensus = File.Exists(Path.Combine(Path.GetDirectoryName(_reportFolder)!, "census.flag"));
            _importTimer.Restart();
            _applyTiming.Clear();
            ImportLog.Write("Import start: World Engine " + Mod.Version + "; centre "
                + latitude.ToString("0.######", CultureInfo.InvariantCulture) + ", " + longitude.ToString("0.######", CultureInfo.InvariantCulture)
                + "; scale " + scale.ToString("0.##", CultureInfo.InvariantCulture) + "; map " + mapSize.ToString("0", CultureInfo.InvariantCulture) + " m"
                + "; Layers " + string.Join(", ", request.Layers) + "; Detail level " + request.DetailLevel + "; force invalid shapes " + (request.ForceInvalidShape ? "on" : "off") + "; force roads in water " + (request.ForceInWater ? "on" : "off") + "; tree density " + request.TreeDensity
                + "; smoothing " + request.Smoothing
                + "; check of built roads " + (_recheckBuiltRoads ? "on" : "off") + "; diagnostic tables " + (_diagnosticTables ? "on" : "off")
                + "; parking lots " + (_wantParkingLots ? "on" : "off")
                + "; road-cull patch " + RoadCullPatch.Status);
            // The place check and a Go to search share the download cache with the Import: both are
            // cancelled now and their results dropped (the cache takes an answer written twice). A
            // finished check stays, for the estimate after this Import.
            if (_check != null) CancelPlaceCheck();
            _goToSearchCancel?.Cancel();
            if (request.Includes(Layer.Roads)) StartRoadBuilderProbe();
            _request = request;
            _cancel = new CancellationTokenSource();
            _planningRoadCount = 0;
            _latestProgress = PanelTexts.StartingProgress;
            _panel.Progress = _latestProgress;
            _panel.Step = ImportStep.Planning;
            _panel.StepShare = 0;
            _problems.Clear();
            _panel.Problems = Array.Empty<LayerProblem>();
            ForgetLastImport();
            _panel.ConfirmingCancel = false;
            StartTimeEstimate();
            StartFramePacing();
            _step = Step.Planning;
        }

        /// <summary>Import was pressed but none starts; the panel says why until the next Import starts or ends.</summary>
        private void Refuse(ImportRefusal refusal, string detail = "")
        {
            _panel.Refusal = refusal;
            _panel.RefusalDetail = detail;
        }

        private void StartPlanning(ImportRequest request, CancellationToken token)
        {
            request.PreviewMappedGroundPaint = ImportExperiments.PreviewMappedGroundPaint ?? request.PreviewMappedGroundPaint;
            request.PreviewBathymetry = ImportExperiments.PreviewBathymetry ?? request.PreviewBathymetry;
            if (request.Includes(Layer.Roads) || request.Includes(Layer.Rail) || request.Includes(Layer.Paths))
            {
                request.RoadCatalogue = ReadRoadCatalogue();
                var catalogue = request.RoadCatalogue;
                ImportLog.Write("Road catalogue: " + (catalogue == null ? "unavailable" : catalogue.Types.Count + " road types, "
                    + _roadBuilderTypes.Count + " from Road Builder, " + catalogue.Tracks.Count + " track types, game " + catalogue.GameVersion));
            }
            if (request.Includes(Layer.Fences))
            {
                try { (request.FencePrefab, request.HedgePrefab) = FencePrefabInspector.Describe(World); }
                catch (Exception ex) { ImportLog.Write("Fence prefabs are unavailable: " + ex.Message); }
            }
            string cacheFolder = _cacheFolder;
            request.PlanningRoadCount = count => _planningRoadCount = count;
            var progress = new LatestProgress(this);
            _planning = Task.Run(async () =>
            {
                // Every download attempt (server, outcome, duration) goes to the progress log. Windows'
                // own HTTP stack speaks TLS 1.3, which overpass-api.de requires and the game's does not.
                using (var source = new DownloadedSourceData(cacheFolder, Network.WindowsHttpHandler.CreateOrManaged(ImportLog.Write), ImportLog.Write))
                    return await ImportPlanner.PlanAsync(request, source, progress, token).ConfigureAwait(false);
            }, token);
        }

        /// <summary>Width of the playable area in CS2 metres as the game reports it, or 0 when unknown.</summary>
        private float PlayableWidth()
        {
            float width = World.GetOrCreateSystemManaged<TerrainSystem>().playableArea.x;
            return width > 0 && !float.IsInfinity(width) && !float.IsNaN(width) ? width : 0f;
        }

        private void ShowProgress(string text)
        {
            _panel.Progress = text ?? string.Empty;
        }

        /// <summary>The panel's step of the running Import (ticket #85); its share starts at none.</summary>
        private void ShowStep(ImportStep step)
        {
            if (_panel.Step == step) return;
            _panel.Step = step;
            _panel.StepShare = 0;
        }

        /// <summary>How far the current step is, 0 to 1, for a step that knows.</summary>
        private void ShowStepShare(double share) => _panel.StepShare = share;

        private void AddProblems(IEnumerable<LayerProblem> problems)
        {
            _problems.AddRange(problems);
            _panel.Problems = _problems.ToArray();
        }

        /// <summary>Ends the Import; a report, when there is one, is shown and saved to a file.</summary>
        private void End(ImportEnd end, ImportReport? report, string detail = "")
        {
            string progress = PanelTexts.ReportEndLine(end, detail);
            string summary = string.Empty;
            if (report != null)
            {
                report = ReportRoadBuilderUsage(report);
                if (_applyStarted) _applyTiming[_applies[_applyIndex].Layer] = _layerTimer.Elapsed;
                if (_planningTiming != null) report = report.WithTiming(_planningTiming, _applyTiming, _importTimer.Elapsed);
                // The panel and the log get the short report; the saved file has every entry.
                var timer = System.Diagnostics.Stopwatch.StartNew();
                summary = report.ToSummaryText(PanelModel.ReportEntriesPerOutcome);
                string path = SaveReport(progress, report, out int length);
                Mod.Log.Info("WorldEngine Import report (full report in " + path + "):\n" + summary);
                ImportLog.Write("Import end: " + progress + "; report " + length + " characters, " + summary.Length + " shown, written in " + timer.ElapsedMilliseconds + " ms");
                _panel.ReportPath = path;
                _panel.ReportFolder = File.Exists(path) ? Path.GetDirectoryName(path) ?? string.Empty : string.Empty;
            }
            else ImportLog.Write("Import end: " + progress);
            RestoreFramePacing();
            try
            {
                LearnRates(end);
            }
            catch (Exception ex)
            {
                // The Import still ends; only this machine's rates are not updated.
                Mod.Log.Error("WorldEngine could not learn the step times: " + ex);
            }
            _panel.ConfirmingCancel = false;
            // If Roads was empty or skipped, the map kept its original side.
            if (end == ImportEnd.Finished && _editorMap) _panel.LeftHandTraffic = CityConfig.leftHandTraffic;
            _panel.End = end;
            _panel.EndDetail = detail;
            _panel.Refusal = ImportRefusal.None;
            _panel.Report = report;
            _cancel?.Dispose();
            _cancel = null;
            _planning = null;
            _planningTiming = null;
            ClearRoadBuilderProbe();
            _roadBuilderTypes.Clear();
            _roadBuilderChosen = false;
            _roadBuilderCataloguePath = null;
            _request = null;
            _report = null;
            _applies = new List<LayerApply>();
            _runner.Clear(); // a tree or parking batch queued before a Cancel is dropped
            ResetParking();
            ForgetGround();
            _waterCheckPlan = null;
            _roadWarnings = null;
            _stoppingCheck = false;
            Done(); // resets the Roads step for the next Import
            TrafficDone();
            CulDeSacsDone();
            RoundaboutsDone();
            RailDone();
            _step = Step.Idle;
        }

        /// <summary>Writes the report as text and JSON with a timestamped name; returns the text file's path, or why it failed.</summary>
        private string SaveReport(string outcome, ImportReport report, out int length)
        {
            string text = report.ToText();
            length = text.Length;
            try
            {
                Directory.CreateDirectory(_reportFolder);
                string name = "import-report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                string textPath = Path.Combine(_reportFolder, name + ".txt");
                var header = new StringBuilder()
                    .Append("WorldEngine Import report, ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n')
                    .Append("Centre: ").Append(_request!.Centre.LatitudeDegrees.ToString("0.######", CultureInfo.InvariantCulture)).Append(", ")
                    .Append(_request.Centre.LongitudeDegrees.ToString("0.######", CultureInfo.InvariantCulture))
                    .Append("; scale ").Append(_request.Scale.ToString("0.##", CultureInfo.InvariantCulture))
                    .Append("; Layers: ").Append(string.Join(", ", _request.Layers)).Append('\n')
                    .Append(outcome).Append("\n\n");
                File.WriteAllText(textPath, header + text, new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(_reportFolder, name + ".json"), report.ToJson(), new UTF8Encoding(false));
                return textPath;
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine could not save the Import report: " + ex);
                return "The report could not be saved: " + ex.Message;
            }
        }

        /// <summary>
        /// One Layer's work on the map, run once per frame until it returns true. <see cref="Stop"/>,
        /// when present, asks a Layer that applies across frames to stop at its next safe point; it
        /// returns true when the Layer will wind down as it is stepped, false when nothing of it is
        /// on the map yet and it can simply be dropped.
        /// </summary>
        private sealed class LayerApply
        {
            public LayerApply(Layer layer, Func<bool> step, Func<bool>? stop = null) { Layer = layer; Step = step; Stop = stop; }
            public Layer Layer { get; }
            public Func<bool> Step { get; }
            public Func<bool>? Stop { get; }
        }

        /// <summary>Keeps only the latest step text; the main thread copies it to the binding.</summary>
        private sealed class LatestProgress : IProgress<string>
        {
            private readonly ImportSystem _owner;
            public LatestProgress(ImportSystem owner) { _owner = owner; }
            public void Report(string value) { _owner._latestProgress = value ?? string.Empty; }
        }
    }
}
