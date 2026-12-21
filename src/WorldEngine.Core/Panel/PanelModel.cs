using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Panel
{
    /// <summary>
    /// Decides what the panel shows (texts, which controls are enabled, the progress line) from a
    /// <see cref="PanelInput"/>. The Mod feeds it and passes the <see cref="PanelView"/> to the
    /// interface, which only draws it. Keeps the last report's summary so a view can be made every frame.
    /// </summary>
    public sealed class PanelModel
    {
        /// <summary>The Scales the panel steps through, in percent. ImportRequest accepts 25% to 400%.</summary>
        public static readonly IReadOnlyList<int> ScaleSteps = new[] { 25, 50, 75, 100, 110, 120, 130, 150, 200, 300, 400 };

        /// <summary>Entries of each outcome the log's short report lists per Layer; the saved report lists all.</summary>
        public const int ReportEntriesPerOutcome = 5;

        /// <summary>The first screen (ticket #83); every other option is in the Advanced fold.</summary>
        private static readonly string[] ChoosingSections = { "search", "detailLevel", "scale", "generate", "advanced" };
        /// <summary>The Advanced fold's groups (ticket #84) in order, Developer last, and the parts each holds.</summary>
        private static readonly (string Id, string[] Sections)[] AdvancedFoldGroups =
        {
            ("area", new[] { "place", "scaleStepper" }),
            ("build", new[] { "layers" }),
            ("look", new[] { "treeDensity", "smoothing", "mappedGroundPaint", "realSeaFloor" }),
            ("roads", new[] { "leftHandTraffic", "roadClasses", "roadBuilder", "parkingLots" }),
            ("developer", new[] { "developer" }),
        };

        /// <summary>The ids of the Advanced groups, in order; the toggleAdvancedGroup trigger takes one.</summary>
        public static readonly IReadOnlyList<string> AdvancedGroupIds = AdvancedFoldGroups.Select(g => g.Id).ToArray();

        /// <summary>The Layer checkboxes under their headings in What to build; every Layer is in exactly one.</summary>
        private static readonly (string Label, Layer[] Layers)[] LayerHeadings =
        {
            (PanelTexts.LandLayers, new[] { Layer.Terrain, Layer.Ground, Layer.Climate }),
            (PanelTexts.WaterLayers, new[] { Layer.Water }),
            (PanelTexts.RoadLayers, new[] { Layer.Roads, Layer.RoadNames, Layer.TrafficControl, Layer.CulDeSacs, Layer.Roundabouts, Layer.RoadUpgrades, Layer.Paths, Layer.OutsideConnections }),
            (PanelTexts.RailLayers, new[] { Layer.Rail }),
            (PanelTexts.NatureLayers, new[] { Layer.Trees, Layer.Fences, Layer.NaturalResources }),
        };
        /// <summary>Go to is only on the finished screen (ticket #96).</summary>
        private static readonly string[] ImportingSections = { "progress" };
        private static readonly string[] FinishedSections = { "progress", "back", "summary", "nextSteps", "report", "problemReport", "knownLimits", "goTo" };

        private static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
        {
            ["title"] = PanelTexts.Title,
            ["close"] = PanelTexts.Close,
            ["stagePlace"] = PanelTexts.StagePlace,
            ["stageGenerate"] = PanelTexts.StageGenerate,
            ["stageFinished"] = PanelTexts.StageFinished,
            ["placeGroup"] = PanelTexts.PlaceGroup,
            ["summaryGroup"] = PanelTexts.SummaryGroup,
            ["reportGroup"] = PanelTexts.ReportGroup,
            ["closeButton"] = PanelTexts.CloseButton,
            ["emptyMapLine"] = PanelTexts.EmptyMapLine,
            ["latitude"] = PanelTexts.LatitudeLabel,
            ["longitude"] = PanelTexts.LongitudeLabel,
            ["scale"] = PanelTexts.ScaleGroup,
            ["smallerScale"] = PanelTexts.SmallerScale,
            ["largerScale"] = PanelTexts.LargerScale,
            ["layers"] = PanelTexts.LayersGroup,
            ["detailLevel"] = PanelTexts.DetailLevelGroup,
            ["treeDensity"] = PanelTexts.TreeDensityGroup,
            ["roadClasses"] = PanelTexts.RoadClassesGroup,
            ["smoothing"] = PanelTexts.SmoothingGroup,
            ["goTo"] = PanelTexts.GoToGroup,
            ["goToBox"] = PanelTexts.GoToBox,
            ["clearGoTo"] = PanelTexts.ClearGoTo,
            ["clearButton"] = PanelTexts.ClearButton,
            ["searchPlaceholder"] = PanelTexts.SearchPlaceholder,
            ["search"] = PanelTexts.Search,
            ["showCredits"] = PanelTexts.ShowCredits,
            ["hideCredits"] = PanelTexts.HideCredits,
            ["nextSteps"] = PanelTexts.NextStepsGroup,
        };

        /// <summary>The tooltips of the options that are not one control.</summary>
        private static readonly IReadOnlyDictionary<string, string> FieldTooltips = new Dictionary<string, string>
        {
            ["search"] = PanelTexts.SearchTooltip,
            ["place"] = PanelTexts.PlaceTooltip,
            ["scale"] = PanelTexts.ScaleTooltip,
            ["goTo"] = PanelTexts.GoToTooltip,
        };

        private ImportReport? _summarised;
        private IReadOnlyList<string> _summary = new string[0];

        public PanelView View(PanelInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            bool busy = input.Busy;
            bool idle = !busy;
            var layers = new HashSet<Layer>(input.Layers.Where(ImportPlan.ApplyOrder.Contains));
            int step = ScaleStepIndex(input.ScalePercent);
            bool roadBuilder = input.RoadBuilderPresent;
            bool roadBuilderUsable = roadBuilder && input.RoadBuilderReason.Length == 0;
            PanelState state = StateOf(input);
            var openGroups = new HashSet<string>(input.OpenGroups, StringComparer.Ordinal);
            PanelControl[] layerControls = PanelDefaults.AllLayers.Select(l => Checkbox(l.ToString(), PanelTexts.LayerLabel(l), layers.Contains(l), idle, PanelTexts.LayerTooltip(l))).ToArray();
            bool place = HasPlace(input);
            PlaceCheck? check = CurrentCheck(input);
            int suggested = SuggestedPercent(check);
            bool suggest = suggested != 0 && suggested != input.ScalePercent;
            bool finished = state == PanelState.Finished;
            bool asking = busy && input.ConfirmingCancel && !input.CancelRequested;
            // Something is on the map once applying began: the Import finished or was cancelled while applying.
            bool built = finished && (input.End == ImportEnd.Finished || input.End == ImportEnd.Cancelled);
            // Report a problem (ticket #87): the button, then the zip's contents with Create report and Cancel, then the line saying where it went.
            bool confirmingProblemReport = finished && input.ProblemReportStep == ProblemReportStep.Confirming && input.ProblemReport != null;
            bool offerProblemReport = finished && (input.ProblemReportStep == ProblemReportStep.None || input.ProblemReportStep == ProblemReportStep.Failed);
            // The check of built roads runs once the Layers are built; a Cancel during it stops it early, and the Stopped screen says so (ticket #94).
            string anarchy = built ? PanelTexts.RoadsNeedingAnarchy(input.RoadCheck) : string.Empty;
            var view = new PanelView
            {
                Busy = busy,
                State = state,
                Sections = state == PanelState.Importing ? ImportingSections : state == PanelState.Finished ? FinishedSections : ChoosingSections,
                AdvancedGroups = state == PanelState.ChoosingPlace && input.AdvancedOpen
                    ? AdvancedFoldGroups.Select(g => Group(g.Id, roadBuilder ? g.Sections : g.Sections.Where(s => s != "roadBuilder").ToArray(), openGroups.Contains(g.Id))).ToArray()
                    : new PanelGroup[0],
                Advanced = new PanelControl("toggleAdvanced", PanelTexts.Fold(input.AdvancedOpen, PanelTexts.AdvancedFold), true, input.AdvancedOpen),
                PlaceLine = place ? PanelTexts.PlaceLine(input.PlaceName, input.Latitude, input.Longitude) : string.Empty,
                PlaceVersion = input.PlaceVersion,
                DetailDescription = PanelTexts.DetailLevelDescription(input.DetailLevel),
                VersionLine = PanelTexts.VersionLine(input.ModVersion),
                Texts = Labels,
                Tooltips = FieldTooltips,
                Latitude = input.Latitude,
                Longitude = input.Longitude,
                ScaleLabel = PanelTexts.ScaleLabel(input.ScalePercent),
                ScaleDown = new PanelControl("scaleDown", "-", idle && step > 0, tooltip: PanelTexts.ScaleStepperTooltip),
                ScaleUp = new PanelControl("scaleUp", "+", idle && step < ScaleSteps.Count - 1, tooltip: PanelTexts.ScaleStepperTooltip),
                WidthLine = PanelTexts.WidthLine(input.MapSizeMetres, input.ScalePercent),
                CheckLine = input.Checking && place ? PanelTexts.CheckingPlace
                    : check != null && check.Scale == null && check.Failure.Length > 0 ? PanelTexts.CheckFailed(check.Failure) : string.Empty,
                SuggestionLine = suggest ? PanelTexts.Suggested(suggested) : string.Empty,
                SuggestionTooltip = suggest ? PanelTexts.SuggestionTooltip(check!.Scale!) : string.Empty,
                UseSuggestion = new PanelControl("useSuggestion", PanelTexts.UseSuggestion, idle && suggest, visible: suggest),
                ScaleNote = PanelTexts.ScaleNote(input.ScalePercent),
                EstimateLine = !busy && EstimateSeconds(input) is double estimate ? PanelTexts.EstimateLine(estimate) : string.Empty,
                Layers = layerControls,
                LayerGroups = LayerHeadings.Select(h => new PanelLayerGroup(h.Label,
                    h.Layers.Select(l => layerControls.Single(c => c.Id == l.ToString())).ToArray())).ToArray(),
                DetailLevels = Choices(input.DetailLevel, PanelTexts.DetailLevelLabel, idle, PanelTexts.DetailLevelTooltip),
                ForceInvalidShape = Checkbox("forceInvalidShape", PanelTexts.ForceInvalidShape, input.ForceInvalidShape, idle, PanelTexts.ForceInvalidShapeTooltip),
                RecheckBuiltRoads = Checkbox("recheckBuiltRoads", PanelTexts.RecheckBuiltRoads, input.RecheckBuiltRoads, idle, PanelTexts.RecheckBuiltRoadsTooltip),
                DiagnosticTables = Checkbox("diagnosticTables", PanelTexts.DiagnosticTables, input.DiagnosticTables, idle, PanelTexts.DiagnosticTablesTooltip),
                LeftHandTraffic = Checkbox("leftHandTraffic", PanelTexts.LeftHandTraffic, input.LeftHandTraffic,
                    idle && !input.MapHasContent && layers.Contains(Layer.Roads),
                    input.TrafficSideUnknown ? PanelTexts.UnknownTrafficSideTooltip : PanelTexts.LeftHandTrafficTooltip),
                ParkingLots = Checkbox("parkingLots", PanelTexts.ParkingLots, input.ParkingLots, idle, PanelTexts.ParkingLotsTooltip),
                MappedGroundPaint = Checkbox("mappedGroundPaint", PanelTexts.MappedGroundPaint, input.MappedGroundPaint, idle, PanelTexts.MappedGroundPaintTooltip),
                RealSeaFloor = Checkbox("realSeaFloor", PanelTexts.RealSeaFloor, input.RealSeaFloor, idle, PanelTexts.RealSeaFloorTooltip),
                // Ticket #88: without Road Builder the option is hidden and carries no text; when present but unusable it says why.
                RoadBuilder = roadBuilder
                    ? Checkbox("useRoadBuilder", PanelTexts.UseRoadBuilder, UsesRoadBuilder(input), idle && roadBuilderUsable, PanelTexts.RoadBuilderTooltip)
                    : new PanelControl("useRoadBuilder", string.Empty, false, visible: false),
                RoadBuilderNote = roadBuilder && !roadBuilderUsable ? input.RoadBuilderReason : string.Empty,
                RoadClasses = RoadClassChips(input.RoadClasses, idle, input.DetailLevel),
                TreeDensities = Choices(input.TreeDensity, d => d.ToString(), idle, PanelTexts.TreeDensityTooltip),
                Smoothings = Choices(input.Smoothing, s => s.ToString(), idle, PanelTexts.SmoothingTooltip),
                Import = new PanelControl("import", PanelTexts.ImportButton, idle && place && layers.Count > 0 && !input.MapHasContent, tooltip: PanelTexts.ImportTooltip),
                ImportBlock = !idle ? string.Empty : input.MapHasContent ? PanelTexts.ImportBlocked : !place ? PanelTexts.ChoosePlaceFirst : string.Empty,
                Cancel = new PanelControl("cancel", PanelTexts.CancelButton, busy && !input.CancelRequested, visible: busy && !asking && !input.CancelRequested),
                CancelQuestion = asking ? PanelTexts.CancelQuestion : string.Empty,
                ConfirmCancel = new PanelControl("confirmCancel", PanelTexts.ConfirmCancel, asking, visible: asking),
                KeepImporting = new PanelControl("keepImporting", PanelTexts.KeepImporting, asking, visible: asking),
                Back = new PanelControl("back", PanelTexts.Back, state == PanelState.Finished, visible: state == PanelState.Finished),
                // Show downloads and planning activity. Keep placement retries and refusals in diagnostics.
                Progress = busy ? RunningProgress(input)
                    : input.Refusal != ImportRefusal.None ? PanelTexts.RefusalLine(input.Refusal, input.RefusalDetail)
                    : PanelTexts.EndLine(input.End, input.EndDetail),
                Clock = busy ? PanelTexts.Clock(input.Elapsed) : string.Empty,
                Go = new PanelControl("go", PanelTexts.Go, !input.GoToSearching, tooltip: PanelTexts.GoTooltip),
                GoToHelp = PanelTexts.GoToHelp,
                GoToTargets = input.GoToTargets.Where(t => !t.Diagnostic || input.DiagnosticTables).Select(t => new PanelGoToTarget(t.Name, PanelTexts.Degrees(t.Latitude), PanelTexts.Degrees(t.Longitude))).ToArray(),
                GoToStatus = input.GoToStatus,
                Heading = finished ? PanelTexts.Heading(input.End) : string.Empty,
                Summary = Summary(input.Report),
                // A stopped map is partly built: no advice to save it (its line says to start a new map).
                NextSteps = finished && input.End == ImportEnd.Finished ? (input.LeftHandTraffic ? PanelTexts.LeftHandNextSteps : PanelTexts.NextSteps) : new string[0],
                RoadsNeedingAnarchyLine = anarchy,
                RoadsNeedingAnarchyTooltip = anarchy.Length > 0 ? PanelTexts.RoadsNeedingAnarchyTooltip : string.Empty,
                // The file name only (Open report folder shows the folder); a failed save says why.
                ReportPathLine = input.ReportPath.Length == 0 ? string.Empty
                    : input.ReportFolder.Length > 0 ? PanelTexts.ReportSaved(PanelTexts.FileName(input.ReportPath)) : input.ReportPath,
                OpenReportFolder = new PanelControl("openReportFolder", PanelTexts.OpenReportFolder, finished && input.ReportFolder.Length > 0,
                    visible: finished && input.ReportFolder.Length > 0),
                KnownLimitsFold = new PanelControl("toggleKnownLimits", PanelTexts.Fold(input.KnownLimitsOpen, PanelTexts.KnownLimitsFold), finished, input.KnownLimitsOpen, finished),
                KnownLimitLines = finished && input.KnownLimitsOpen ? PanelTexts.KnownLimits : new string[0],
                ReportProblem = new PanelControl("reportProblem", PanelTexts.ReportProblem, offerProblemReport, visible: offerProblemReport),
                ProblemReportContents = confirmingProblemReport ? PanelTexts.ProblemReportContents(input.ProblemReport!) : new string[0],
                CreateProblemReport = new PanelControl("createProblemReport", PanelTexts.CreateProblemReport, confirmingProblemReport, visible: confirmingProblemReport),
                CancelProblemReport = new PanelControl("cancelProblemReport", PanelTexts.CancelProblemReport, confirmingProblemReport, visible: confirmingProblemReport),
                ProblemReportLine = finished ? PanelTexts.ProblemReportLine(input.ProblemReportStep, input.ProblemReportDetail) : string.Empty,
                Credits = PanelTexts.Credits,
            };
            Steps(view, input);
            return view;
        }

        /// <summary>
        /// Ticket #85: the running Import's steps (fixed by the Layers selected), the current one as
        /// "step N of M", the bar, the time elapsed, the small bar and the Layers that failed.
        /// </summary>
        private static void Steps(PanelView view, PanelInput input)
        {
            if (!input.Busy)
            {
                view.MiniBar = new PanelControl("miniBar", string.Empty, false, visible: false);
                return;
            }
            IReadOnlyList<ImportStep> steps = ImportSteps.For(input.Layers, input.RecheckBuiltRoads, input.ParkingLots);
            // A step not in the list (it should not happen) counts after the steps before it.
            int index = steps.Count(s => s < input.Step);
            bool listed = index < steps.Count && steps[index] == input.Step;
            var failed = new HashSet<ImportStep>(input.Problems.Where(p => !p.Partial).Select(p => ImportSteps.Of(p.Layer)));
            double share = Math.Max(0d, Math.Min(1d, double.IsNaN(input.StepShare) ? 0d : input.StepShare));
            int count = steps.Count, number = Math.Min(index + 1, count);
            view.StepLine = PanelTexts.StepLine(number, count, input.Step);
            view.BarPercent = Math.Max(0, Math.Min(100, (int)Math.Floor((index + (listed ? share : 0d)) * 100d / count)));
            // Before the road count arrives show the start of step one. Use its time
            // estimate only for the bar, reserving the next step for the actual handoff.
            if (listed && input.Step == ImportStep.Planning)
            {
                double estimate = input.Work == null ? double.PositiveInfinity : input.Rates.Seconds(input.Step, input.Work);
                double fraction = Math.Max(share, input.Elapsed.TotalSeconds / Math.Max(1, estimate));
                int end = (int)Math.Floor(100d / count);
                view.BarPercent = Math.Max(1, Math.Min(end - 1, (int)Math.Ceiling(Math.Min(1d, fraction) * 100d / count)));
            }
            view.ElapsedLine = PanelTexts.ElapsedLine(input.Elapsed);
            double? left = TimeEstimate.Left(steps, input.Step, share, input.Elapsed, input.Work, input.Rates, input.Times);
            view.TimeLeftLine = PanelTexts.TimeLeftLine(left);
            view.Steps = steps.Select((s, i) => new PanelStep(s.ToString(), PanelTexts.StepName(s),
                failed.Contains(s) ? "failed" : i < index ? "done" : i == index && listed ? "current" : "waiting")).ToArray();
            view.Problems = input.Problems.Select(PanelTexts.ProblemLine).ToArray();
            view.MiniBar = new PanelControl("miniBar", PanelTexts.MiniBarLine(number, count, input.Step, left), true);
        }

        private static string RunningProgress(PanelInput input)
        {
            if (input.CancelRequested) return PanelTexts.Stopping;
            if (input.DiagnosticTables || input.Step == ImportStep.Parking) return input.Progress;
            if (input.Step != ImportStep.Planning) return string.Empty;
            // Some progress lines include the entire breakdown of road decisions.
            string line = input.Progress;
            if (line.Length <= 120) return line;
            int end = line.LastIndexOf(' ', 117);
            return line.Substring(0, end > 0 ? end : 117) + "...";
        }

        /// <summary>The work guessed from the place check of the place shown, at the Scale shown; null before the check has finished.</summary>
        public static WorkUnits? GuessedWork(PanelInput input) => WorkUnits.FromCheck(CurrentCheck(input), input.ScalePercent, input.MapSizeMetres);

        /// <summary>
        /// Ticket #93: the seconds an Import of the Layers, Scale and Road Detail shown would take on
        /// this machine, from the place check of the place shown; null before it has finished.
        /// </summary>
        public static double? EstimateSeconds(PanelInput input)
        {
            WorkUnits? work = GuessedWork(input);
            return work == null ? (double?)null : TimeEstimate.Seconds(ImportSteps.For(input.Layers, input.RecheckBuiltRoads, input.ParkingLots), work, input.Rates);
        }

        /// <summary>The Scale one step smaller (<paramref name="direction"/> -1) or larger (+1), staying within <see cref="ScaleSteps"/>.</summary>
        public static int StepScale(int scalePercent, int direction)
        {
            int step = ScaleStepIndex(scalePercent) + Math.Sign(direction);
            return ScaleSteps[Math.Max(0, Math.Min(ScaleSteps.Count - 1, step))];
        }

        /// <summary>
        /// The Scale after Use: the suggestion of the current place check, when there is one; else the
        /// Scale as it is. The suggestion is advice only and never moves the Scale by itself (ticket #92).
        /// </summary>
        public static int ScaleAfterUse(PanelInput input)
        {
            int suggested = SuggestedPercent(CurrentCheck(input));
            return suggested != 0 ? suggested : input.ScalePercent;
        }

        /// <summary>
        /// The Import asks for Road Builder types (ticket #88): only when the option is on and Road
        /// Builder is present and usable. Otherwise the game's own road types are used, with nothing
        /// waiting on Road Builder; a remembered "on" is ignored while Road Builder is absent.
        /// </summary>
        public static bool UsesRoadBuilder(PanelInput input) =>
            input.WantRoadBuilder && input.RoadBuilderPresent && input.RoadBuilderReason.Length == 0;

        /// <summary>The <see cref="PlaceCheck.Key"/> of the place, Road Detail and map the panel shows.</summary>
        public static string PlaceKey(PanelInput input) =>
            PlaceCheck.Key(input.Latitude, input.Longitude, input.DetailLevel, input.MapSizeMetres);

        /// <summary>The Import trigger's payload: "latitude|longitude|scale", the scale 1 at 1:1.</summary>
        public static string ImportPayload(PanelInput input) =>
            input.Latitude + "|" + input.Longitude + "|" + (input.ScalePercent / 100d).ToString("R", CultureInfo.InvariantCulture);

        /// <summary>
        /// Go to's full payload "latitude|longitude|centreLatitude|centreLongitude|scale" from the
        /// typed "latitude|longitude": an empty field means the Import centre.
        /// </summary>
        public static string GoToPayload(string typed, PanelInput input)
        {
            string[] fields = (typed ?? string.Empty).Split('|');
            string latitude = fields[0].Trim(), longitude = fields.Length > 1 ? fields[1].Trim() : string.Empty;
            if (latitude.Length == 0) latitude = input.Latitude.Trim();
            if (longitude.Length == 0) longitude = input.Longitude.Trim();
            return latitude + "|" + longitude + "|" + input.Latitude + "|" + input.Longitude + "|"
                + (input.ScalePercent / 100d).ToString("R", CultureInfo.InvariantCulture);
        }

        /// <summary>Generating while an Import runs; finished once one ended, until Back clears the ending; else choosing a place.</summary>
        private static PanelState StateOf(PanelInput input) =>
            input.Busy ? PanelState.Importing : input.End != ImportEnd.None ? PanelState.Finished : PanelState.ChoosingPlace;

        /// <summary>The input's place check when it is for the place shown; null otherwise, and while no place is chosen.</summary>
        private static PlaceCheck? CurrentCheck(PanelInput input) =>
            input.PlaceCheck != null && HasPlace(input) && input.PlaceCheck.Place == PlaceKey(input) ? input.PlaceCheck : null;

        /// <summary>A place is chosen: the latitude (-90 to 90) and longitude (-180 to 180) read as decimal degrees.</summary>
        public static bool HasPlace(PanelInput input) =>
            Degrees(input.Latitude, 90d) && Degrees(input.Longitude, 180d);

        private static bool Degrees(string text, double limit) =>
            double.TryParse((text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            && !double.IsNaN(value) && value >= -limit && value <= limit;

        /// <summary>Shared by the coordinate fields and the place picker. Only a new
        /// valid centre can replace the player's own choice.</summary>
        public static void EditCoordinates(PanelInput input, string latitude, string longitude)
        {
            input.Latitude = latitude;
            input.Longitude = longitude;
            input.PlaceName = string.Empty;
            if (!HasPlace(input) || input.MapHasContent || input.Busy) return;
            var centre = (double.Parse(latitude, CultureInfo.InvariantCulture), double.Parse(longitude, CultureInfo.InvariantCulture));
            if (input.TrafficCentre == centre) return;
            input.TrafficCentre = centre;
            bool? left = TrafficSide.LeftAt(centre.Item1, centre.Item2);
            input.TrafficSideUnknown = !left.HasValue;
            if (left.HasValue) input.LeftHandTraffic = left.Value;
        }

        /// <summary>
        /// The place picked from the search (or typed in it as coordinates): "latitude|longitude|name",
        /// the name empty for coordinates. Sets the place and its name and tells the interface to drop
        /// what was typed in the Latitude and Longitude fields; false, and nothing changed, for anything
        /// that is no place.
        /// </summary>
        public static bool SetPlace(PanelInput input, string payload)
        {
            string[] parts = (payload ?? string.Empty).Split(new[] { '|' }, 3);
            if (parts.Length < 2) return false;
            var place = new PanelInput { Latitude = parts[0].Trim(), Longitude = parts[1].Trim() };
            if (!HasPlace(place)) return false;
            EditCoordinates(input, place.Latitude, place.Longitude);
            input.PlaceName = parts.Length > 2 ? parts[2].Trim() : string.Empty;
            input.PlaceVersion++;
            return true;
        }

        /// <summary>
        /// What the last Import left on the panel goes: its ending, refusal, report, check of built roads
        /// and problem report. Back and the start of the next Import call it.
        /// </summary>
        public static void ForgetLastImport(PanelInput input)
        {
            input.End = ImportEnd.None;
            input.EndDetail = string.Empty;
            input.Refusal = ImportRefusal.None;
            input.RefusalDetail = string.Empty;
            input.Report = null;
            input.ReportPath = string.Empty;
            input.ReportFolder = string.Empty;
            input.RoadCheck = null;
            input.ProblemReportStep = ProblemReportStep.None;
            input.ProblemReport = null;
            input.ProblemReportDetail = string.Empty;
            input.KnownLimitsOpen = false;
        }

        /// <summary>
        /// A map was loaded or unloaded (spec #82, story 29): the panel is back to choosing a place,
        /// with no place, Scale 100% and nothing of the last Import or place check. The settings
        /// (Layers, Road Detail, Look, Developer) stay as chosen.
        /// </summary>
        public static void NewMap(PanelInput input)
        {
            ForgetLastImport(input);
            input.Latitude = PanelDefaults.Latitude;
            input.Longitude = PanelDefaults.Longitude;
            input.PlaceName = string.Empty;
            input.PlaceVersion++;
            input.ScalePercent = PanelDefaults.ScalePercent;
            input.LeftHandTraffic = false;
            input.TrafficCentre = null;
            input.TrafficSideUnknown = false;
            input.Checking = false;
            input.PlaceCheck = null;
            input.GoToTargets = Array.Empty<GoToTarget>();
            input.GoToStatus = string.Empty;
            input.GoToSearching = false;
            input.ConfirmingCancel = false;
            input.Problems = Array.Empty<LayerProblem>();
        }

        /// <summary>The check's suggested Scale in percent when it is one of the steps; 0 when there is none.</summary>
        private static int SuggestedPercent(PlaceCheck? check)
        {
            if (check?.Scale == null) return 0;
            int percent = (int)Math.Round(check.Scale.Scale * 100d);
            return ScaleSteps.Contains(percent) ? percent : 0;
        }

        private static int ScaleStepIndex(int scalePercent)
        {
            for (int i = 0; i < ScaleSteps.Count; i++)
                if (ScaleSteps[i] == scalePercent) return i;
            return ScaleSteps.Count(s => s < scalePercent);
        }

        private IReadOnlyList<string> Summary(ImportReport? report)
        {
            if (report == null) return new string[0];
            if (!ReferenceEquals(report, _summarised))
            {
                _summary = PanelTexts.SummaryLines(report);
                _summarised = report;
            }
            return _summary;
        }

        private static PanelGroup Group(string id, string[] sections, bool open) =>
            new PanelGroup(new PanelControl(id, PanelTexts.Fold(open, PanelTexts.AdvancedGroup(id)), true, open), open ? sections : new string[0]);

        private static PanelControl Checkbox(string id, string text, bool isChecked, bool enabled, string tooltip) =>
            new PanelControl(id, PanelTexts.Checkbox(isChecked, text), enabled, isChecked, tooltip: tooltip);

        /// <summary>The All chip, then one chip per road class; Local has nothing to add at Road Detail Main roads.</summary>
        private static PanelControl[] RoadClassChips(RoadClasses chosen, bool idle, DetailLevel level)
        {
            bool all = RoadClassChoice.Text(chosen) == "All";
            var chips = new List<PanelControl> { new PanelControl("All", PanelTexts.RoadClassesAll, idle, all, tooltip: PanelTexts.RoadClassesTooltip) };
            foreach (RoadClasses one in RoadClassChoice.Each)
                chips.Add(new PanelControl(one.ToString(), one.ToString(), idle && (one != RoadClasses.Local || level != DetailLevel.MainRoads),
                    !all && (chosen & one) != 0, tooltip: PanelTexts.RoadClassesTooltip));
            return chips.ToArray();
        }

        private static PanelControl[] Choices<T>(T chosen, Func<T, string> label, bool enabled, string tooltip) where T : struct, Enum =>
            ((T[])Enum.GetValues(typeof(T))).Select(v => new PanelControl(v.ToString(), label(v), enabled, v.Equals(chosen), tooltip: tooltip)).ToArray();
    }
}
