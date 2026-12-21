using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Panel
{
    /// <summary>Why the last press of Import did not start one.</summary>
    public enum ImportRefusal
    {
        None,
        BadCoordinates,
        ScaleNotANumber,
        NoMapSize,
        NoLayer,
        /// <summary>A second Import on one map would stack a second network and forest on the first.</summary>
        MapNotEmpty,
        /// <summary>The Import request refused a value; the detail is its message.</summary>
        OutOfRange,
    }

    /// <summary>How the last Import ended.</summary>
    public enum ImportEnd
    {
        None,
        Finished,
        CancelledBeforePlanning,
        CancelledWhilePlanning,
        /// <summary>The detail is the error's message.</summary>
        PlanningFailed,
        /// <summary>Cancelled while applying; the detail lists the Layers already applied.</summary>
        Cancelled,
        AbandonedMapUnloaded,
        AbandonedShutDown,
    }

    /// <summary>The panel's settings as a new game session starts.</summary>
    public static class PanelDefaults
    {
        /// <summary>No place: each new map starts with an empty search and no place chosen (spec #82, story 29).</summary>
        public const string Latitude = "";
        public const string Longitude = "";
        public const int ScalePercent = 100;
        public const DetailLevel DetailLevel = Import.DetailLevel.Streets;
        /// <summary>On by default (docs/adr/0003-force-invalid-shape.md).</summary>
        public const bool ForceInvalidShape = true;
        public const TreeDensity TreeDensity = Import.TreeDensity.Medium;
        public const RoadClasses RoadClasses = Import.RoadClasses.All;
        public const Smoothing Smoothing = Import.Smoothing.Light;
        /// <summary>Off: the game's own road types, also when Road Builder is installed (ticket #88).</summary>
        public const bool WantRoadBuilder = false;
        /// <summary>The check of built roads under the rules of a city runs after every Import that built roads.</summary>
        public const bool RecheckBuiltRoads = true;
        /// <summary>The built-roads, placement-flags and road-warnings tables are not written: they are large and only for finding faults.</summary>
        public const bool DiagnosticTables = false;
        /// <summary>Parking lots are still a trial: off unless the player turns them on (the owner, 2026-12-07).</summary>
        public const bool ParkingLots = false;
        public const bool MappedGroundPaint = true;
        public const bool RealSeaFloor = true;

        /// <summary>The Layers offered by the panel, in Layer order.</summary>
        public static IEnumerable<Layer> AllLayers => ImportPlan.ApplyOrder.OrderBy(l => l);

        /// <summary>The Layers checked when the player has no saved preferences.</summary>
        public static IEnumerable<Layer> Layers => AllLayers;
    }

    /// <summary>
    /// What the panel model decides from: the settings, the place and Scale, the Import's progress,
    /// how it ended and its report. The Mod keeps one and fills it in; nothing here touches the game.
    /// </summary>
    public sealed class PanelInput
    {
        public IEnumerable<Layer> Layers { get; set; } = PanelDefaults.Layers;
        public DetailLevel DetailLevel { get; set; } = PanelDefaults.DetailLevel;
        public bool ForceInvalidShape { get; set; } = PanelDefaults.ForceInvalidShape;
        public TreeDensity TreeDensity { get; set; } = PanelDefaults.TreeDensity;
        public RoadClasses RoadClasses { get; set; } = PanelDefaults.RoadClasses;
        public Smoothing Smoothing { get; set; } = PanelDefaults.Smoothing;
        public bool RecheckBuiltRoads { get; set; } = PanelDefaults.RecheckBuiltRoads;
        public bool DiagnosticTables { get; set; } = PanelDefaults.DiagnosticTables;
        public bool ParkingLots { get; set; } = PanelDefaults.ParkingLots;

        /// <summary>Per map, like the place and Scale. Never changes the player's New Game defaults.</summary>
        public bool LeftHandTraffic { get; set; }
        internal (double Latitude, double Longitude)? TrafficCentre { get; set; }
        internal bool TrafficSideUnknown { get; set; }
        public bool MappedGroundPaint { get; set; } = PanelDefaults.MappedGroundPaint;
        public bool RealSeaFloor { get; set; } = PanelDefaults.RealSeaFloor;

        /// <summary>The option "Use Road Builder roads" as chosen or remembered; it applies only while Road Builder is usable (<see cref="PanelModel.UsesRoadBuilder"/>).</summary>
        public bool WantRoadBuilder { get; set; } = PanelDefaults.WantRoadBuilder;

        /// <summary>Road Builder is loaded in the game, usable or not; false until checked. Without it the panel never mentions Road Builder.</summary>
        public bool RoadBuilderPresent { get; set; }

        /// <summary>Why Road Builder cannot be used; empty when it can.</summary>
        public string RoadBuilderReason { get; set; } = PanelTexts.CheckingRoadBuilder;

        /// <summary>The Import centre as typed or picked, in decimal degrees; empty until a place is chosen.</summary>
        public string Latitude { get; set; } = PanelDefaults.Latitude;
        public string Longitude { get; set; } = PanelDefaults.Longitude;

        /// <summary>The name of the place picked from the search; empty for typed coordinates.</summary>
        public string PlaceName { get; set; } = string.Empty;

        /// <summary>Counts the times the place was set from outside the Latitude and Longitude fields (a pick, a new map), so the interface drops what was typed in them.</summary>
        public int PlaceVersion { get; set; }

        /// <summary>One of <see cref="PanelModel.ScaleSteps"/>; 100 is 1:1.</summary>
        public int ScalePercent { get; set; } = PanelDefaults.ScalePercent;

        /// <summary>Width of the playable area in CS2 metres; 0 when no map is open.</summary>
        public double MapSizeMetres { get; set; }

        /// <summary>
        /// The map already has roads or trees (the test the Import applies before it refuses a second
        /// Import), sampled while the panel is idle; Generate is then disabled, with no override.
        /// </summary>
        public bool MapHasContent { get; set; }

        /// <summary>The Advanced fold is open; closed when a game session starts.</summary>
        public bool AdvancedOpen { get; set; }

        /// <summary>The ids of the open Advanced groups (<see cref="PanelModel.AdvancedGroupIds"/>); all closed when a game session starts.</summary>
        public IEnumerable<string> OpenGroups { get; set; } = Array.Empty<string>();

        /// <summary>The mod's version text, shown in the panel.</summary>
        public string ModVersion { get; set; } = string.Empty;

        /// <summary>An Import is running (planning or applying).</summary>
        public bool Busy { get; set; }

        /// <summary>The running Import's latest step text, passed through as it is.</summary>
        public string Progress { get; set; } = string.Empty;

        /// <summary>Time since the running Import started.</summary>
        public TimeSpan Elapsed { get; set; }

        /// <summary>Cancel was pressed and the panel asks whether to stop; cleared by the answer or the Import's end.</summary>
        public bool ConfirmingCancel { get; set; }

        /// <summary>The Import was told to stop and is winding down to its next safe point.</summary>
        public bool CancelRequested { get; set; }

        /// <summary>The step the running Import is on (ticket #85).</summary>
        public ImportStep Step { get; set; }

        /// <summary>How far the current step is, 0 to 1, when it knows (trees planted, ground strips written); else 0.</summary>
        public double StepShare { get; set; }

        /// <summary>This machine's rate per step (ticket #93): the defaults, or what the mod's data folder keeps.</summary>
        public ImportRates Rates { get; set; } = ImportRates.Defaults;

        /// <summary>The running Import's work, from its plan; null while the plan is still being worked out.</summary>
        public WorkUnits? Work { get; set; }

        /// <summary>When each step of the running Import began and how long the finished ones took.</summary>
        public StepTimes Times { get; set; } = new StepTimes();

        /// <summary>The selected Layers of the running Import that could not be planned or failed on the map.</summary>
        public IReadOnlyList<LayerProblem> Problems { get; set; } = Array.Empty<LayerProblem>();

        public ImportRefusal Refusal { get; set; }
        public string RefusalDetail { get; set; } = string.Empty;

        public ImportEnd End { get; set; }
        public string EndDetail { get; set; } = string.Empty;

        /// <summary>The last Import's report; null before one ends, or when it ended without one.</summary>
        public ImportReport? Report { get; set; }

        /// <summary>Where the full report was saved, or why it could not be.</summary>
        public string ReportPath { get; set; } = string.Empty;

        /// <summary>The folder holding the saved report; empty when it was not saved.</summary>
        public string ReportFolder { get; set; } = string.Empty;

        /// <summary>The last Import's check of built roads; null when it did not run.</summary>
        public RoadCheckResult? RoadCheck { get; set; }

        /// <summary>The finished screen's "Beta: known limits" fold is open.</summary>
        public bool KnownLimitsOpen { get; set; }

        /// <summary>Where Report a problem is (ticket #87); back to None on Back and when an Import starts.</summary>
        public ProblemReportStep ProblemReportStep { get; set; }

        /// <summary>The problem report made when Report a problem was pressed; the panel lists its files.</summary>
        public ProblemReport? ProblemReport { get; set; }

        /// <summary>Where the problem report's zip was written, or why it could not be.</summary>
        public string ProblemReportDetail { get; set; } = string.Empty;

        /// <summary>The automatic place check (ticket #92) is running; Generate does not wait for it.</summary>
        public bool Checking { get; set; }

        /// <summary>The last place check that ended; shown only while it is for the place, Detail level and map shown.</summary>
        public PlaceCheck? PlaceCheck { get; set; }

        public IReadOnlyList<GoToTarget> GoToTargets { get; set; } = Array.Empty<GoToTarget>();
        public string GoToStatus { get; set; } = string.Empty;

        /// <summary>The Go to box's place search runs (ticket #96); Go waits for it.</summary>
        public bool GoToSearching { get; set; }

        /// <summary>A copy that does not change with this one (its Layers copied too), for work on a background task.</summary>
        public PanelInput Snapshot()
        {
            var copy = (PanelInput)MemberwiseClone();
            copy.Layers = Layers.ToArray();
            copy.OpenGroups = OpenGroups.ToArray();
            return copy;
        }
    }
}
