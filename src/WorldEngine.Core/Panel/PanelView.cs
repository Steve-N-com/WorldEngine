using System.Collections.Generic;
using System.Text;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Panel
{
    /// <summary>The panel's three states (ticket #83).</summary>
    public enum PanelState
    {
        /// <summary>No Import runs and none has ended since Back: the first screen.</summary>
        ChoosingPlace,
        /// <summary>An Import runs.</summary>
        Importing,
        /// <summary>An Import ended (finished, cancelled, failed or abandoned) and Back was not pressed yet.</summary>
        Finished,
    }

    /// <summary>One button, checkbox or choice of the panel: its id (the value sent back), label and state.</summary>
    public sealed class PanelControl
    {
        public PanelControl(string id, string label, bool enabled, bool isChecked = false, bool visible = true, string tooltip = "")
        {
            Id = id; Label = label; Enabled = enabled; Checked = isChecked; Visible = visible; Tooltip = tooltip;
        }

        public string Id { get; }
        public string Label { get; }
        public bool Enabled { get; }
        public bool Checked { get; }
        public bool Visible { get; }

        /// <summary>One or two sentences shown on hover; empty for none.</summary>
        public string Tooltip { get; }

        internal void Write(StringBuilder json) => json.Append("{\"id\":").Append(JsonText.Quote(Id))
            .Append(",\"label\":").Append(JsonText.Quote(Label))
            .Append(",\"enabled\":").Append(Enabled ? "true" : "false")
            .Append(",\"checked\":").Append(Checked ? "true" : "false")
            .Append(",\"visible\":").Append(Visible ? "true" : "false")
            .Append(",\"tooltip\":").Append(JsonText.Quote(Tooltip)).Append('}');
    }

    /// <summary>One step of the running Import: its id (the <see cref="ImportStep"/> name), name in words and status.</summary>
    public sealed class PanelStep
    {
        public PanelStep(string id, string name, string status) { Id = id; Name = name; Status = status; }

        public string Id { get; }
        public string Name { get; }

        /// <summary>"done", "current", "waiting" or "failed".</summary>
        public string Status { get; }
    }

    /// <summary>A Go to quick target as the panel lists it; the latitude and longitude go into the Go to fields.</summary>
    public sealed class PanelGoToTarget
    {
        public PanelGoToTarget(string name, string latitude, string longitude) { Name = name; Latitude = latitude; Longitude = longitude; }

        public string Name { get; }
        public string Latitude { get; }
        public string Longitude { get; }
    }

    /// <summary>One collapsed group of the Advanced fold: its open or close button, and its parts while open.</summary>
    public sealed class PanelGroup
    {
        public PanelGroup(PanelControl toggle, IReadOnlyList<string> sections) { Toggle = toggle; Sections = sections; }

        /// <summary>Opens or closes the group; its id is the group's id, checked while open.</summary>
        public PanelControl Toggle { get; }

        /// <summary>The parts the group draws, in order; empty while it is closed.</summary>
        public IReadOnlyList<string> Sections { get; }
    }

    /// <summary>A heading of the Layer checkboxes (Land, Water, Roads and paths, Rail, Nature) and its Layers.</summary>
    public sealed class PanelLayerGroup
    {
        public PanelLayerGroup(string label, IReadOnlyList<PanelControl> layers) { Label = label; Layers = layers; }

        public string Label { get; }
        public IReadOnlyList<PanelControl> Layers { get; }
    }

    /// <summary>
    /// Everything the panel shows, decided by <see cref="PanelModel"/>. An empty line is not shown.
    /// The interface draws it from <see cref="ToJson"/> and holds no decisions of its own.
    /// </summary>
    public sealed class PanelView
    {
        internal PanelView() { }

        public bool Busy { get; internal set; }

        public PanelState State { get; internal set; }

        /// <summary>
        /// The parts the panel draws in this state, in order. Choosing a place: "search", "detailLevel",
        /// "scale", "generate", "advanced". Generating: "progress". Finished: "progress", "back",
        /// "summary", "nextSteps", "report" (the saved report's line and Open report folder), "problemReport", "knownLimits",
        /// "goTo". The version and the credits are drawn below them in every state.
        /// </summary>
        public IReadOnlyList<string> Sections { get; internal set; } = new string[0];

        /// <summary>The groups inside the open Advanced fold, in order; empty while it is closed or not shown.</summary>
        public IReadOnlyList<PanelGroup> AdvancedGroups { get; internal set; } = new PanelGroup[0];

        /// <summary>Opens or closes the Advanced fold; checked while it is open.</summary>
        public PanelControl Advanced { get; internal set; } = null!;

        /// <summary>The place Generate uses, with its name when picked from the search; empty while no place is chosen.</summary>
        public string PlaceLine { get; internal set; } = string.Empty;

        /// <summary>Changes when the place was set from outside the Latitude and Longitude fields; the interface then drops what was typed in them.</summary>
        public int PlaceVersion { get; internal set; }

        /// <summary>One line under the chosen Road Detail.</summary>
        public string DetailDescription { get; internal set; } = string.Empty;

        public string VersionLine { get; internal set; } = string.Empty;

        /// <summary>The fixed labels, by name (see <see cref="PanelModel"/> for the names).</summary>
        public IReadOnlyDictionary<string, string> Texts { get; internal set; } = new Dictionary<string, string>();

        /// <summary>The tooltips of the options that are not one control: "search", "place", "scale" and "goTo".</summary>
        public IReadOnlyDictionary<string, string> Tooltips { get; internal set; } = new Dictionary<string, string>();

        public string Latitude { get; internal set; } = string.Empty;
        public string Longitude { get; internal set; } = string.Empty;
        public string ScaleLabel { get; internal set; } = string.Empty;
        public PanelControl ScaleDown { get; internal set; } = null!;
        public PanelControl ScaleUp { get; internal set; } = null!;
        public string WidthLine { get; internal set; } = string.Empty;
        /// <summary>"Checking this place..." while the place check runs, or why it found nothing.</summary>
        public string CheckLine { get; internal set; } = string.Empty;

        /// <summary>"Suggested: N%", only while the suggestion differs from the Scale.</summary>
        public string SuggestionLine { get; internal set; } = string.Empty;

        /// <summary>Why the Scale is suggested; shown over the suggestion line and Use.</summary>
        public string SuggestionTooltip { get; internal set; } = string.Empty;

        /// <summary>Sets the Scale to the suggestion; visible with the suggestion line.</summary>
        public PanelControl UseSuggestion { get; internal set; } = null!;
        public string ScaleNote { get; internal set; } = string.Empty;

        /// <summary>
        /// "Estimated time: about 25 minutes" near Generate once the place check has finished, for the
        /// Scale, Road Detail and Layers chosen; empty before (ticket #93).
        /// </summary>
        public string EstimateLine { get; internal set; } = string.Empty;
        public IReadOnlyList<PanelControl> Layers { get; internal set; } = new PanelControl[0];

        /// <summary>The same Layer checkboxes as <see cref="Layers"/>, under their headings.</summary>
        public IReadOnlyList<PanelLayerGroup> LayerGroups { get; internal set; } = new PanelLayerGroup[0];
        public IReadOnlyList<PanelControl> DetailLevels { get; internal set; } = new PanelControl[0];
        public PanelControl ForceInvalidShape { get; internal set; } = null!;
        public PanelControl RecheckBuiltRoads { get; internal set; } = null!;
        public PanelControl DiagnosticTables { get; internal set; } = null!;
        public PanelControl LeftHandTraffic { get; internal set; } = null!;
        public PanelControl ParkingLots { get; internal set; } = null!;
        public PanelControl MappedGroundPaint { get; internal set; } = null!;
        public PanelControl RealSeaFloor { get; internal set; } = null!;
        public PanelControl RoadBuilder { get; internal set; } = null!;
        public string RoadBuilderNote { get; internal set; } = string.Empty;
        public IReadOnlyList<PanelControl> TreeDensities { get; internal set; } = new PanelControl[0];
        public IReadOnlyList<PanelControl> Smoothings { get; internal set; } = new PanelControl[0];
        /// <summary>The road classes to build: the All chip, then Highways, Arterials, Collectors and Local; several can be on.</summary>
        public IReadOnlyList<PanelControl> RoadClasses { get; internal set; } = new PanelControl[0];
        public PanelControl Import { get; internal set; } = null!;

        /// <summary>Asks whether to stop; hidden while the question is open and once the Import was told to stop.</summary>
        public PanelControl Cancel { get; internal set; } = null!;

        /// <summary>The question Cancel asks; empty when none is open.</summary>
        public string CancelQuestion { get; internal set; } = string.Empty;

        /// <summary>The answers to the question: stop at the next safe point, or go on.</summary>
        public PanelControl ConfirmCancel { get; internal set; } = null!;
        public PanelControl KeepImporting { get; internal set; } = null!;

        /// <summary>Why Generate is disabled: the map has content, or no place is chosen; empty when it is not blocked.</summary>
        public string ImportBlock { get; internal set; } = string.Empty;

        /// <summary>Finished: back to choosing a place.</summary>
        public PanelControl Back { get; internal set; } = null!;

        /// <summary>
        /// While generating, the detailed step text (only with the diagnostic tables on) or that it is
        /// stopping; else why the last press of Generate was refused, or the line under the finished
        /// screen's heading (none when it finished).
        /// </summary>
        public string Progress { get; internal set; } = string.Empty;

        /// <summary>Elapsed time of the running Import as mm:ss; empty when none runs.</summary>
        public string Clock { get; internal set; } = string.Empty;

        /// <summary>"Step N of M: name" of the running Import; empty when none runs (ticket #85).</summary>
        public string StepLine { get; internal set; } = string.Empty;

        /// <summary>The share of the steps done, 0 to 100, for the bar.</summary>
        public int BarPercent { get; internal set; }

        /// <summary>"Time elapsed: mm:ss" of the running Import; empty when none runs.</summary>
        public string ElapsedLine { get; internal set; } = string.Empty;

        /// <summary>"About 14 minutes left", or "Time left: working out the plan" before there is a plan; empty when none runs (ticket #93).</summary>
        public string TimeLeftLine { get; internal set; } = string.Empty;

        /// <summary>Every step of the running Import in order, with its status; empty when none runs.</summary>
        public IReadOnlyList<PanelStep> Steps { get; internal set; } = new PanelStep[0];

        /// <summary>The Layers of the running Import that could not be planned or failed, one line each.</summary>
        public IReadOnlyList<string> Problems { get; internal set; } = new string[0];

        /// <summary>The small bar shown while the panel is closed: visible while generating, its label the step and its number.</summary>
        public PanelControl MiniBar { get; internal set; } = null!;

        public PanelControl Go { get; internal set; } = null!;
        public string GoToHelp { get; internal set; } = string.Empty;
        public IReadOnlyList<PanelGoToTarget> GoToTargets { get; internal set; } = new PanelGoToTarget[0];
        public string GoToStatus { get; internal set; } = string.Empty;

        /// <summary>The finished screen's mark: "Finished", "Stopped", "Failed" or "Abandoned"; empty in the other states.</summary>
        public string Heading { get; internal set; } = string.Empty;

        /// <summary>The last Import report in at most eight lines, in the player's words (<see cref="PanelTexts.SummaryLines"/>).</summary>
        public IReadOnlyList<string> Summary { get; internal set; } = new string[0];

        /// <summary>What to do with the map; only when it finished (a stopped map is partly built).</summary>
        public IReadOnlyList<string> NextSteps { get; internal set; } = new string[0];

        /// <summary>How many built roads need the Anarchy mod to be changed in a city, drawn with the summary; empty unless the check of built roads ran.</summary>
        public string RoadsNeedingAnarchyLine { get; internal set; } = string.Empty;

        /// <summary>The tooltip of that line: why the game rejects the edits; empty with the line.</summary>
        public string RoadsNeedingAnarchyTooltip { get; internal set; } = string.Empty;

        public string ReportPathLine { get; internal set; } = string.Empty;

        /// <summary>Opens the folder holding the saved report; shown once it was saved.</summary>
        public PanelControl OpenReportFolder { get; internal set; } = null!;

        /// <summary>Opens or closes "Beta: known limits"; checked while open.</summary>
        public PanelControl KnownLimitsFold { get; internal set; } = null!;

        /// <summary>The known limits while their fold is open on the finished screen; else empty.</summary>
        public IReadOnlyList<string> KnownLimitLines { get; internal set; } = new string[0];

        /// <summary>Report a problem (ticket #87): shown on the finished screen until its zip is made.</summary>
        public PanelControl ReportProblem { get; internal set; } = null!;

        /// <summary>What the zip will hold, listed after Report a problem was pressed; else empty.</summary>
        public IReadOnlyList<string> ProblemReportContents { get; internal set; } = new string[0];

        /// <summary>Makes the zip, opens its folder and the new GitHub issue; Cancel closes the list.</summary>
        public PanelControl CreateProblemReport { get; internal set; } = null!;
        public PanelControl CancelProblemReport { get; internal set; } = null!;

        /// <summary>Where the zip was saved, or why it could not be; empty before.</summary>
        public string ProblemReportLine { get; internal set; } = string.Empty;

        public IReadOnlyList<string> Credits { get; internal set; } = new string[0];

        /// <summary>The view as one JSON object for the panel binding; keys are the property names in camel case.</summary>
        public string ToJson()
        {
            var json = new StringBuilder(2048);
            json.Append("{\"busy\":").Append(Busy ? "true" : "false");
            Text(json, "state", StateName(State));
            Strings(json, "sections", Sections);
            json.Append(",\"advancedGroups\":[");
            for (int i = 0; i < AdvancedGroups.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append("{\"toggle\":");
                AdvancedGroups[i].Toggle.Write(json);
                Strings(json, "sections", AdvancedGroups[i].Sections);
                json.Append('}');
            }
            json.Append(']');
            Control(json, "advanced", Advanced);
            Text(json, "placeLine", PlaceLine);
            json.Append(",\"placeVersion\":").Append(PlaceVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Text(json, "detailDescription", DetailDescription);
            Text(json, "versionLine", VersionLine);
            Dictionary(json, "texts", Texts);
            Dictionary(json, "tooltips", Tooltips);
            Text(json, "latitude", Latitude);
            Text(json, "longitude", Longitude);
            Text(json, "scaleLabel", ScaleLabel);
            Control(json, "scaleDown", ScaleDown);
            Control(json, "scaleUp", ScaleUp);
            Text(json, "widthLine", WidthLine);
            Text(json, "checkLine", CheckLine);
            Text(json, "suggestionLine", SuggestionLine);
            Text(json, "suggestionTooltip", SuggestionTooltip);
            Control(json, "useSuggestion", UseSuggestion);
            Text(json, "scaleNote", ScaleNote);
            Text(json, "estimateLine", EstimateLine);
            Controls(json, "layers", Layers);
            json.Append(",\"layerGroups\":[");
            for (int i = 0; i < LayerGroups.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append("{\"label\":").Append(JsonText.Quote(LayerGroups[i].Label));
                Controls(json, "layers", LayerGroups[i].Layers);
                json.Append('}');
            }
            json.Append(']');
            Controls(json, "detailLevels", DetailLevels);
            Control(json, "forceInvalidShape", ForceInvalidShape);
            Control(json, "recheckBuiltRoads", RecheckBuiltRoads);
            Control(json, "diagnosticTables", DiagnosticTables);
            Control(json, "leftHandTraffic", LeftHandTraffic);
            Control(json, "parkingLots", ParkingLots);
            Control(json, "mappedGroundPaint", MappedGroundPaint);
            Control(json, "realSeaFloor", RealSeaFloor);
            Control(json, "roadBuilder", RoadBuilder);
            Text(json, "roadBuilderNote", RoadBuilderNote);
            Controls(json, "treeDensities", TreeDensities);
            Controls(json, "smoothings", Smoothings);
            Controls(json, "roadClasses", RoadClasses);
            Control(json, "import", Import);
            Control(json, "cancel", Cancel);
            Text(json, "cancelQuestion", CancelQuestion);
            Control(json, "confirmCancel", ConfirmCancel);
            Control(json, "keepImporting", KeepImporting);
            Control(json, "back", Back);
            Text(json, "importBlock", ImportBlock);
            Text(json, "progress", Progress);
            Text(json, "clock", Clock);
            Text(json, "stepLine", StepLine);
            json.Append(",\"barPercent\":").Append(BarPercent.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Text(json, "elapsedLine", ElapsedLine);
            Text(json, "timeLeftLine", TimeLeftLine);
            json.Append(",\"steps\":[");
            for (int i = 0; i < Steps.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append("{\"id\":").Append(JsonText.Quote(Steps[i].Id))
                    .Append(",\"name\":").Append(JsonText.Quote(Steps[i].Name))
                    .Append(",\"status\":").Append(JsonText.Quote(Steps[i].Status)).Append('}');
            }
            json.Append(']');
            Strings(json, "problems", Problems);
            Control(json, "miniBar", MiniBar);
            Control(json, "go", Go);
            Text(json, "goToHelp", GoToHelp);
            json.Append(",\"goToTargets\":[");
            for (int i = 0; i < GoToTargets.Count; i++)
            {
                PanelGoToTarget target = GoToTargets[i];
                if (i > 0) json.Append(',');
                json.Append("{\"name\":").Append(JsonText.Quote(target.Name))
                    .Append(",\"latitude\":").Append(JsonText.Quote(target.Latitude))
                    .Append(",\"longitude\":").Append(JsonText.Quote(target.Longitude)).Append('}');
            }
            json.Append(']');
            Text(json, "goToStatus", GoToStatus);
            Text(json, "heading", Heading);
            Strings(json, "summary", Summary);
            Strings(json, "nextSteps", NextSteps);
            Text(json, "roadsNeedingAnarchyLine", RoadsNeedingAnarchyLine);
            Text(json, "roadsNeedingAnarchyTooltip", RoadsNeedingAnarchyTooltip);
            Text(json, "reportPathLine", ReportPathLine);
            Control(json, "openReportFolder", OpenReportFolder);
            Control(json, "knownLimitsFold", KnownLimitsFold);
            Strings(json, "knownLimitLines", KnownLimitLines);
            Control(json, "reportProblem", ReportProblem);
            Strings(json, "problemReportContents", ProblemReportContents);
            Control(json, "createProblemReport", CreateProblemReport);
            Control(json, "cancelProblemReport", CancelProblemReport);
            Text(json, "problemReportLine", ProblemReportLine);
            Strings(json, "credits", Credits);
            return json.Append('}').ToString();
        }

        private static void Dictionary(StringBuilder json, string key, IReadOnlyDictionary<string, string> values)
        {
            json.Append(",\"").Append(key).Append("\":{");
            bool first = true;
            foreach (KeyValuePair<string, string> text in values)
            {
                if (!first) json.Append(',');
                first = false;
                json.Append(JsonText.Quote(text.Key)).Append(':').Append(JsonText.Quote(text.Value));
            }
            json.Append('}');
        }

        private static void Strings(StringBuilder json, string key, IReadOnlyList<string> values)
        {
            json.Append(",\"").Append(key).Append("\":[");
            for (int i = 0; i < values.Count; i++) json.Append(i > 0 ? "," : string.Empty).Append(JsonText.Quote(values[i]));
            json.Append(']');
        }

        /// <summary>The state as the interface reads it: "choosing", "importing" or "finished".</summary>
        private static string StateName(PanelState state) => state switch
        {
            PanelState.Importing => "importing",
            PanelState.Finished => "finished",
            _ => "choosing",
        };

        private static void Text(StringBuilder json, string key, string value) =>
            json.Append(",\"").Append(key).Append("\":").Append(JsonText.Quote(value));

        private static void Control(StringBuilder json, string key, PanelControl control)
        {
            json.Append(",\"").Append(key).Append("\":");
            control.Write(json);
        }

        private static void Controls(StringBuilder json, string key, IReadOnlyList<PanelControl> controls)
        {
            json.Append(",\"").Append(key).Append("\":[");
            for (int i = 0; i < controls.Count; i++)
            {
                if (i > 0) json.Append(',');
                controls[i].Write(json);
            }
            json.Append(']');
        }
    }
}
