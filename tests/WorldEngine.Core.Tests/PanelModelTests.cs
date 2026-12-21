using System;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Search;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The panel model (ticket #91): what the panel shows, decided in Core from the settings, the
    /// Import's progress and the Import report. The expected texts are the panel's texts before #91.
    /// </summary>
    internal static class PanelModelTests
    {
        private static int _checks;

        public static int Run()
        {
            _checks = 0;
            ThreeStates();
            GenerateBlockedOnAMapWithContent();
            ANewMapStartsWithNoPlace();
            SimpleScreen();
            TheBetaVersion();
            AdvancedFold();
            TrafficSide();
            DeveloperSwitches();
            Tooltips();
            RememberedSettings();
            Idle();
            AnImportRunning();
            AnImportFinished();
            TheFinishedScreen();
            TheStoppedScreen();
            ReportAProblem();
            RoadsThatNeedAnarchy();
            CancelAsksFirst();
            ARefusedSecondImport();
            OtherEndsAndRefusals();
            ImportNeedsALayer();
            RoadBuilder();
            ScaleSuggestion();
            PlaceCheckLine();
            PlaceCheckTiming();
            ScaleSteps();
            Payloads();
            GoTo();
            TextsAndJson();
            StepsFromTheLayersSelected();
            StepsWhileGenerating();
            FailedLayersAreNamed();
            TimeEstimateShown();
            Console.WriteLine("Panel model tests: PASS (" + _checks + ")");
            return _checks;
        }

        private static PanelView View(PanelInput input) => new PanelModel().View(input);

        /// <summary>Ticket #83: choosing a place, generating, finished.</summary>
        private static void ThreeStates()
        {
            Check(View(new PanelInput()).State == PanelState.ChoosingPlace, "states: a new panel is choosing a place");
            Check(View(new PanelInput { Refusal = ImportRefusal.BadCoordinates }).State == PanelState.ChoosingPlace, "states: a refused Generate stays on choosing a place");
            Check(View(new PanelInput { Busy = true }).State == PanelState.Importing, "states: a running Import is generating");
            Check(View(new PanelInput { Busy = true, End = ImportEnd.Finished }).State == PanelState.Importing, "states: a new Import generates even after an earlier ending");
            Check(View(new PanelInput { End = ImportEnd.Finished, Report = SampleReport() }).State == PanelState.Finished, "states: an ended Import is finished");
            Check(View(new PanelInput { End = ImportEnd.CancelledWhilePlanning }).State == PanelState.Finished, "states: an Import cancelled while planning is finished too");
            string json = View(new PanelInput { Busy = true }).ToJson();
            Check(json.Contains("\"state\":\"importing\""), "states: the JSON names the state");
            Check(View(new PanelInput { End = ImportEnd.Finished }).Back.Label == "Back" && View(new PanelInput { End = ImportEnd.Finished }).Back.Enabled,
                "states: finished offers Back to choosing a place");
        }

        /// <summary>Ticket #83: a map with roads or trees disables Generate, with no override.</summary>
        private static void GenerateBlockedOnAMapWithContent()
        {
            PanelView empty = View(AtDavis(new PanelInput { MapSizeMetres = 14336 }));
            Check(empty.Import.Label == "Generate" && empty.Import.Enabled, "generate: on an empty map Generate is enabled");
            Check(empty.ImportBlock.Length == 0, "generate: no block message on an empty map");
            PanelView full = View(new PanelInput { MapSizeMetres = 14336, MapHasContent = true });
            Check(!full.Import.Enabled, "generate: a map with roads or trees disables Generate");
            Check(full.ImportBlock == "Start a new empty map to generate here", "generate: the block message: " + full.ImportBlock);
            PanelView everything = View(new PanelInput
            {
                MapSizeMetres = 14336, MapHasContent = true, ForceInvalidShape = true, WantRoadBuilder = true, RoadBuilderPresent = true, RoadBuilderReason = string.Empty,
                AdvancedOpen = true, Layers = new[] { Layer.Terrain },
            });
            Check(!everything.Import.Enabled && everything.ImportBlock.Length > 0, "generate: no setting overrides the block");
            Check(View(new PanelInput { MapHasContent = true, Busy = true }).ImportBlock.Length == 0,"generate: no block message while generating");
            Check(View(new PanelInput { MapHasContent = true, Refusal = ImportRefusal.MapNotEmpty }).Progress
                == "This map already has roads or trees. Start a new empty map to generate here.", "generate: the refusal of a second Import says the same");
        }

        /// <summary>In-game finding 6 and 7, spec story 29: no place until one is chosen; a pick sets it with its name; a new map starts clean.</summary>
        private static void ANewMapStartsWithNoPlace()
        {
            var input = new PanelInput { MapSizeMetres = 14336, Checking = true, PlaceCheck = CheckOfDavis(Advice120()) };
            PanelView view = View(input);
            Check(view.PlaceLine.Length == 0 && view.Latitude.Length == 0 && view.Longitude.Length == 0, "no place: no Place line and empty fields");
            Check(view.CheckLine.Length == 0 && view.SuggestionLine.Length == 0 && view.EstimateLine.Length == 0, "no place: no check, suggestion or estimate");
            Check(!view.Import.Enabled && view.ImportBlock == "Choose a place first: search for it or type its coordinates.",
                "no place: Generate is disabled, with a line asking for a place: " + view.ImportBlock);
            Check(View(new PanelInput { MapSizeMetres = 14336, MapHasContent = true }).ImportBlock == "Start a new empty map to generate here", "no place on a map with content: the map's line");
            Check(!View(new PanelInput { Latitude = DavisLatitude, MapSizeMetres = 14336 }).Import.Enabled, "half a place: Generate is disabled");

            Check(PanelModel.SetPlace(input, "38.5449|-121.7405|Davis, Yolo County, California, United States"), "pick: the place is set");
            view = View(input);
            Check(view.PlaceLine == "Place: Davis, Yolo County, California, United States (38.5449, -121.7405)", "pick: the Place line names the place: " + view.PlaceLine);
            Check(view.Latitude == DavisLatitude && view.Longitude == DavisLongitude && view.Import.Enabled && view.ImportBlock.Length == 0,
                "pick: the Area fields hold the place and Generate is enabled");
            Check(view.CheckLine == "Checking this place..." && view.SuggestionLine == "Suggested: 120%", "pick: the place check is shown for the place");
            int version = view.PlaceVersion;
            Check(PanelModel.SetPlace(input, "37.7749|-122.4194|") && input.PlaceName.Length == 0 && View(input).PlaceLine == "Place: 37.7749, -122.4194",
                "typed coordinates: the place without a name");
            Check(View(input).PlaceVersion == version + 1 && View(input).ToJson().Contains("\"placeVersion\":" + (version + 1)), "pick: the interface is told to drop what was typed in the fields");
            Check(!PanelModel.SetPlace(input, "95|10|Nowhere") && input.Latitude == "37.7749" && !PanelModel.SetPlace(input, "nothing"), "pick: no place from anything that is no place");

            var old = AtDavis(new PanelInput
            {
                MapSizeMetres = 14336, ScalePercent = 150, PlaceName = "Davis", End = ImportEnd.Finished, Report = SampleReport(), ReportPath = @"C:\r\a.txt", ReportFolder = @"C:\r",
                RoadCheck = new RoadCheckResult(10, 10, 1), PlaceCheck = CheckOfDavis(Advice120()), GoToTargets = new[] { new GoToTarget("Map centre", 38.5449, -121.7405, 0, 0) },
                GoToStatus = "Camera at 1, 2", ProblemReportStep = ProblemReportStep.Created, ProblemReportDetail = @"C:\r\p.zip", KnownLimitsOpen = true, DetailLevel = DetailLevel.Everything,
            });
            PanelModel.NewMap(old);
            PanelView fresh = View(old);
            Check(fresh.State == PanelState.ChoosingPlace && fresh.PlaceLine.Length == 0 && !fresh.Import.Enabled && fresh.Latitude.Length == 0, "new map: choosing a place, with no place");
            using (var parsed = System.Text.Json.JsonDocument.Parse(fresh.ToJson())) Check(parsed.RootElement.GetProperty("state").GetString() == "choosing", "new map: the view is JSON the interface can read");
            using (var parsed = System.Text.Json.JsonDocument.Parse(View(new PanelInput()).ToJson())) Check(parsed.RootElement.GetProperty("texts").GetProperty("title").GetString() == "World Engine", "no map: the view is JSON the interface can read");
            Check(fresh.ScaleLabel == "1:1 (100%)" && fresh.Summary.Count == 0 && fresh.ReportPathLine.Length == 0 && fresh.GoToTargets.Count == 0 && fresh.GoToStatus.Length == 0,
                "new map: Scale 100%, no report and no Go to");
            Check(old.PlaceCheck == null && old.RoadCheck == null && old.ProblemReportStep == ProblemReportStep.None && old.PlaceName.Length == 0 && !old.KnownLimitsOpen,
                "new map: no place check, check of built roads or problem report kept");
            Check(old.DetailLevel == DetailLevel.Everything, "new map: the settings stay as chosen");
        }

        /// <summary>Ticket #83: the first screen shows only the place search, Road Detail, the Scale line, Generate, the version and the empty-map line.</summary>
        private static void SimpleScreen()
        {
            PanelView view = View(AtDavis(new PanelInput { MapSizeMetres = 14336, ModVersion = "0.0.1+1a2b3c4d" }));
            Check(view.Sections.SequenceEqual(new[] { "search", "detailLevel", "scale", "generate", "advanced" }), "simple: the first screen's parts in order: " + string.Join(",", view.Sections));
            Check(view.Texts["detailLevel"] == "Road Detail", "simple: the Detail level reads Road Detail");
            Check(view.DetailLevels.Single(d => d.Checked).Id == "Streets", "simple: Streets is chosen by default");
            Check(view.DetailDescription == "Main roads and streets, without driveways and parking aisles.", "simple: the line under Streets: " + view.DetailDescription);
            Check(View(new PanelInput { DetailLevel = DetailLevel.MainRoads }).DetailDescription == "Motorways and main roads only; the fastest.", "simple: the line under Main roads");
            Check(View(new PanelInput { DetailLevel = DetailLevel.Everything }).DetailDescription == "Every road, with driveways, parking aisles and tracks; the slowest.", "simple: the line under Everything");
            Check(view.ScaleLabel == "1:1 (100%)" && view.WidthLine == "Real-world width: 14.3 km", "simple: the Scale at 100% with the real-world width");
            Check(view.Texts["emptyMapLine"] == "Needs a new empty map. Generating cannot be undone.", "simple: the empty-map line");
            Check(view.VersionLine == "Version 0.0.1+1a2b3c4d", "simple: the mod's version: " + view.VersionLine);
            Check(View(new PanelInput()).VersionLine == "Version unknown", "simple: a version that could not be read");
            Check(view.PlaceLine == "Place: 38.5449, -121.7405", "simple: the place Generate uses: " + view.PlaceLine);
            Check(view.Texts["searchPlaceholder"] == "Place name or coordinates", "simple: the search takes a name or coordinates, in a placeholder short enough not to be cut off");

            PanelView generating = View(new PanelInput { Busy = true });
            Check(generating.Sections.SequenceEqual(new[] { "progress" }), "generating: the progress line, and no Go to until the Import finished: " + string.Join(",", generating.Sections));
            Check(generating.AdvancedGroups.Count == 0, "generating: no Advanced fold");
            PanelView finished = View(new PanelInput { End = ImportEnd.Finished, Report = SampleReport(), AdvancedOpen = true });
            Check(finished.Sections.SequenceEqual(new[] { "progress", "back", "summary", "nextSteps", "report", "problemReport", "knownLimits", "goTo" }),
                "finished: the ending, Back, the summary, what to do next, the report, Report a problem, the known limits and Go to: " + string.Join(",", finished.Sections));
            Check(finished.AdvancedGroups.Count == 0, "finished: no Advanced fold, even when it was left open");

            PlaceSearchOutcome typed = PlaceSearch.SearchAsync(" 37.7749, -122.4194 ", new NoDownloads(), System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            Check(typed.Results.Count == 1 && typed.Results[0].Latitude == 37.7749 && typed.Results[0].Longitude == -122.4194 && typed.Message.Length == 0,
                "search: typed coordinates are a place without a download");
            Check(typed.Results[0].DisplayName == "Typed coordinates" && typed.Results[0].Type == "decimal degrees", "search: the typed place's line");
            Check(PlaceSearch.SearchAsync("37.7749 -122.4194", new NoDownloads(), System.Threading.CancellationToken.None).GetAwaiter().GetResult().Results.Count == 1,
                "search: coordinates separated by a space");
            Check(PlaceSearch.SearchAsync("95, 10", new NoDownloads(), System.Threading.CancellationToken.None).GetAwaiter().GetResult().Message
                == "Search is unavailable right now; enter coordinates instead.", "search: numbers out of range are searched as a name");
        }

        /// <summary>
        /// Ticket #95: the beta reads 0.9.0-beta.9 in the panel (the Mod passes its informational
        /// version, with the commit after "+") and in what the mod tells the services it downloads
        /// from; the short credits line names every source of the full credits.
        /// </summary>
        private static void TheBetaVersion()
        {
            Check(View(new PanelInput { ModVersion = "0.9.0-beta.9+1a2b3c4d" }).VersionLine == "Version 0.9.0-beta.9+1a2b3c4d", "version: the panel shows the beta version");
            Check(ClientIdentity.Version == "0.9.0-beta.9", "version: the version Core sends: " + ClientIdentity.Version);
            Check(ClientIdentity.UserAgent == "WorldEngine-CS2-mod/0.9.0-beta.9 (Cities: Skylines II map importer)", "version: the User-Agent: " + ClientIdentity.UserAgent);
            string line = View(new PanelInput()).Texts["showCredits"];
            Check(new[] { "OpenStreetMap", "OpenFreeMap", "ESA WorldCover", "USGS", "Copernicus", "NASA POWER", "Beck et al." }.All(line.Contains),
                "version: the short credits line names every source: " + line);
        }

        /// <summary>Tickets #83 and #84: every other option sits in the Advanced fold, in collapsed groups.</summary>
        private static void AdvancedFold()
        {
            PanelView closed = View(new PanelInput());
            Check(closed.Advanced.Id == "toggleAdvanced" && closed.Advanced.Label == "+ Advanced" && !closed.Advanced.Checked && closed.Advanced.Enabled, "advanced: closed by default");
            Check(closed.AdvancedGroups.Count == 0, "advanced: nothing of it shows while closed");
            PanelView open = View(new PanelInput { AdvancedOpen = true, RoadBuilderPresent = true });
            Check(open.Advanced.Label == "- Advanced" && open.Advanced.Checked, "advanced: open");
            Check(open.AdvancedGroups.Select(g => g.Toggle.Label).SequenceEqual(new[] { "+ Area", "+ What to build", "+ Look", "+ Roads", "+ Developer" }),
                "advanced: five groups, Developer last, each closed: " + string.Join(",", open.AdvancedGroups.Select(g => g.Toggle.Label)));
            Check(open.AdvancedGroups.All(g => g.Sections.Count == 0 && !g.Toggle.Checked && g.Toggle.Enabled), "advanced: a closed group shows nothing of itself");
            Check(open.AdvancedGroups.Select(g => g.Toggle.Id).SequenceEqual(new[] { "area", "build", "look", "roads", "developer" }), "advanced: the groups' ids");
            Check(open.Sections.SequenceEqual(closed.Sections), "advanced: opening it leaves the first screen as it is");

            var all = new PanelInput { AdvancedOpen = true, RoadBuilderPresent = true, OpenGroups = new[] { "area", "build", "look", "roads", "developer" } };
            PanelView groups = View(all);
            string Parts(string id) => string.Join(",", groups.AdvancedGroups.Single(g => g.Toggle.Id == id).Sections);
            Check(Parts("area") == "place,scaleStepper", "advanced: Area holds the place fields and the Scale stepper: " + Parts("area"));
            Check(Parts("build") == "layers", "advanced: What to build holds the Layers: " + Parts("build"));
            Check(Parts("look") == "treeDensity,smoothing,mappedGroundPaint,realSeaFloor", "advanced: Look includes both surface controls: " + Parts("look"));
            Check(groups.AdvancedGroups.All(g => !g.Sections.Contains("goTo")), "advanced: no Go to; it is only on the finished screen (ticket #96)");
            Check(Parts("roads") == "leftHandTraffic,roadClasses,roadBuilder,parkingLots", "advanced: traffic side is available before selecting road types: " + Parts("roads"));
            // A player's request: only the freeways, to fill in the rest by hand. All, or any combination of the four classes.
            string Chips(PanelInput input) => string.Join("|", View(input).RoadClasses.Select(c => c.Label + (c.Checked ? "*" : "") + (c.Enabled ? "" : "-")));
            Check(Chips(new PanelInput()) == "All*|Highways|Arterials|Collectors|Local", "road classes: All by default: " + Chips(new PanelInput()));
            Check(Chips(new PanelInput { RoadClasses = RoadClasses.Highways | RoadClasses.Collectors }) == "All|Highways*|Arterials|Collectors*|Local",
                "road classes: a combination marks its classes, not All");
            Check(Chips(new PanelInput { DetailLevel = DetailLevel.MainRoads }) == "All*|Highways|Arterials|Collectors|Local-", "road classes: Local is greyed out at Main roads");
            Check(RoadClassChoice.Toggle(RoadClasses.All, "Highways") == RoadClasses.Highways, "road classes: a class pressed at All starts a combination with it alone");
            Check(RoadClassChoice.Toggle(RoadClasses.Highways, "Arterials") == (RoadClasses.Highways | RoadClasses.Arterials), "road classes: a second class is added");
            Check(RoadClassChoice.Toggle(RoadClasses.Highways | RoadClasses.Arterials, "Highways") == RoadClasses.Arterials, "road classes: a chosen class is taken out");
            Check(RoadClassChoice.Toggle(RoadClasses.Arterials, "Arterials") == RoadClasses.All, "road classes: taking out the last class goes back to All");
            Check(RoadClassChoice.Toggle(RoadClasses.Local, "All") == RoadClasses.All && RoadClassChoice.Toggle(RoadClasses.Local, "Nonsense") == RoadClasses.Local, "road classes: All, and an unknown chip");
            Check(RoadClassChoice.Text(RoadClasses.All) == "All" && RoadClassChoice.Text(RoadClasses.Highways | RoadClasses.Local) == "Highways, Local", "road classes: as text");
            Check(RoadClassChoice.TryParse("Highways,Local", out RoadClasses read) && read == (RoadClasses.Highways | RoadClasses.Local) && RoadClassChoice.TryParse("All", out read) && read == RoadClasses.All
                && !RoadClassChoice.TryParse("Highways,Motorways", out _) && !RoadClassChoice.TryParse("", out _), "road classes: text read back");
            Check(RoadSelection.ClassOf("motorway_link") == RoadClasses.Highways && RoadSelection.ClassOf("trunk") == RoadClasses.Highways && RoadSelection.ClassOf("primary") == RoadClasses.Arterials
                && RoadSelection.ClassOf("secondary_link") == RoadClasses.Arterials && RoadSelection.ClassOf("tertiary") == RoadClasses.Collectors
                && RoadSelection.ClassOf("residential") == RoadClasses.Local && RoadSelection.ClassOf("service") == RoadClasses.Local, "road classes: the class of each road type");
            Check(Parts("developer") == "developer", "advanced: Developer holds the testing switches, not Go to: " + Parts("developer"));
            Check(groups.AdvancedGroups.All(g => g.Toggle.Checked && g.Toggle.Label.StartsWith("- ")), "advanced: an open group is marked open");
            Check(View(new PanelInput { OpenGroups = new[] { "area" } }).AdvancedGroups.Count == 0, "advanced: an open group is hidden while the fold is closed");
            Check(View(new PanelInput { Busy = true, AdvancedOpen = true, OpenGroups = new[] { "area" } }).AdvancedGroups.Count == 0, "advanced: no groups while generating");
            Check(groups.ToJson().Contains("\"advancedGroups\":[{\"toggle\":{\"id\":\"area\""), "advanced: the JSON lists the groups");
            Check(groups.ToJson().Contains("\"sections\":[\"place\",\"scaleStepper\"]"), "advanced: the JSON lists a group's parts");

            string[] layerGroups = groups.LayerGroups.Select(g => g.Label + ": " + string.Join(" ", g.Layers.Select(l => l.Id))).ToArray();
            Check(layerGroups.SequenceEqual(new[]
            {
                "Land: Terrain Ground Climate",
                "Water: Water",
                "Roads and paths: Roads RoadNames TrafficControl CulDeSacs Roundabouts RoadUpgrades Paths OutsideConnections",
                "Rail: Rail",
                "Nature: Trees Fences NaturalResources",
            }), "advanced: the Layers under Land, Water, Roads and paths, Rail and Nature: " + string.Join(" / ", layerGroups));
            Check(groups.LayerGroups.SelectMany(g => g.Layers).Select(l => l.Id).OrderBy(id => id)
                .SequenceEqual(PanelDefaults.AllLayers.Select(l => l.ToString()).OrderBy(id => id)), "advanced: every Layer is in one Layer group");
        }

        private static void TrafficSide()
        {
            var input = new PanelInput();
            Check(View(input).LeftHandTraffic.Enabled && !View(input).LeftHandTraffic.Checked, "traffic: right-hand by default");
            foreach (var (name, lat, lon, left) in new[]
            {
                ("Auckland", "-36.8485", "174.7633", true), ("Wellington", "-41.2866", "174.7756", true),
                ("London", "51.5074", "-0.1278", true), ("Tokyo", "35.6762", "139.6503", true),
                ("Sydney", "-33.8688", "151.2093", true), ("Mumbai", "19.076", "72.8777", true),
                ("Davis", "38.5449", "-121.7405", false), ("Paris", "48.8566", "2.3522", false),
                ("Chicago", "41.8781", "-87.6298", false), ("Hong Kong", "22.5019", "114.1280", true),
                ("Shenzhen", "22.5431", "114.0579", false), ("Kowloon", "22.3193", "114.1694", true)
            })
            {
                var picked = new PanelInput { LeftHandTraffic = !left };
                Check(PanelModel.SetPlace(picked, lat + "|" + lon + "|" + name) && View(picked).LeftHandTraffic.Checked == left,
                    "traffic: picked " + name);
                var typed = new PanelInput { LeftHandTraffic = !left };
                PanelModel.EditCoordinates(typed, lat, "");
                PanelModel.EditCoordinates(typed, lat, lon);
                Check(View(typed).LeftHandTraffic.Checked == left, "traffic: typed " + name);
            }
            PanelModel.SetPlace(input, "-36.8485|174.7633|");
            Check(input.LeftHandTraffic, "traffic: coordinates in place search");
            input.LeftHandTraffic = false;
            PanelModel.SetPlace(input, "-36.84850|174.76330|Auckland");
            Check(!input.LeftHandTraffic, "traffic: the same numeric centre preserves a manual override");
            PanelModel.SetPlace(input, "51.5074|-0.1278|London");
            Check(input.LeftHandTraffic, "traffic: a new centre replaces the override");
            PanelModel.SetPlace(input, "22.2819|114.1589|");
            Check(input.LeftHandTraffic && View(input).LeftHandTraffic.Tooltip.Contains("unknown"),
                "traffic: a waterfront point outside the boundary keeps the chosen side");
            PanelModel.SetPlace(input, "0|0|");
            Check(input.LeftHandTraffic && View(input).LeftHandTraffic.Tooltip.Contains("unknown"),
                "traffic: open ocean keeps the last choice and explains why");
            PanelModel.SetPlace(input, "38.5449|-121.7405|Davis");
            Check(!input.LeftHandTraffic && !View(input).LeftHandTraffic.Tooltip.Contains("unknown"),
                "traffic: the next known place clears the warning");
            input.LeftHandTraffic = true;
            Check(View(input).LeftHandTraffic.Label == "[x] Left-hand traffic" &&
                View(input).ToJson().Contains("\"leftHandTraffic\":{\"id\":\"leftHandTraffic\""), "traffic: left-hand choice reaches the panel");
            input.Busy = true;
            Check(!View(input).LeftHandTraffic.Enabled, "traffic: locked during generation");
            input.Busy = false;
            input.End = ImportEnd.Finished;
            Check(View(input).NextSteps.Last().Contains("left-hand traffic"), "traffic: remind the player to match New Game");
            PanelModel.NewMap(input);
            Check(!input.LeftHandTraffic, "traffic: a different map starts fresh");
            input.Layers = new[] { Layer.Terrain };
            Check(!View(input).LeftHandTraffic.Enabled, "traffic: disabled without Roads");
            input.Layers = new[] { Layer.Roads };
            input.MapHasContent = true;
            Check(!View(input).LeftHandTraffic.Enabled, "traffic: disabled on a populated map");
        }

        /// <summary>Ticket #84: the Developer group's switches and the player defaults.</summary>
        private static void DeveloperSwitches()
        {
            PanelView view = View(new PanelInput());
            Check(view.ForceInvalidShape.Checked && view.ForceInvalidShape.Label == "[x] Force roads the game calls an invalid shape", "developer: forcing is on by default");
            Check(view.RecheckBuiltRoads.Id == "recheckBuiltRoads" && view.RecheckBuiltRoads.Checked && view.RecheckBuiltRoads.Enabled
                && view.RecheckBuiltRoads.Label == "[x] Check the built roads", "developer: the check of built roads is on by default: " + view.RecheckBuiltRoads.Label);
            Check(view.DiagnosticTables.Id == "diagnosticTables" && !view.DiagnosticTables.Checked && view.DiagnosticTables.Enabled
                && view.DiagnosticTables.Label == "[ ] Write the diagnostic tables", "developer: the diagnostic tables are off by default: " + view.DiagnosticTables.Label);
            PanelView switched = View(new PanelInput { ForceInvalidShape = false, RecheckBuiltRoads = false, DiagnosticTables = true });
            Check(!switched.ForceInvalidShape.Checked && !switched.RecheckBuiltRoads.Checked && switched.DiagnosticTables.Checked, "developer: each switch shows its setting");
            PanelView busy = View(new PanelInput { Busy = true });
            Check(!busy.ForceInvalidShape.Enabled && !busy.RecheckBuiltRoads.Enabled && !busy.DiagnosticTables.Enabled, "developer: the switches are disabled while generating");
            var off = View(new PanelInput { MappedGroundPaint = false, RealSeaFloor = false });
            Check(view.MappedGroundPaint.Checked && view.RealSeaFloor.Checked && view.MappedGroundPaint.Enabled && view.RealSeaFloor.Enabled
                && !off.MappedGroundPaint.Checked && !off.RealSeaFloor.Checked
                && !busy.MappedGroundPaint.Enabled && !busy.RealSeaFloor.Enabled,
                "look: both surface options start on, can be turned off, and are locked while generating");
            string json = view.ToJson();
            Check(json.Contains("\"mappedGroundPaint\":{\"id\":\"mappedGroundPaint\"") && json.Contains("\"realSeaFloor\":{\"id\":\"realSeaFloor\""),
                "look: both surface options are sent to the panel");
            Check(json.Contains("\"recheckBuiltRoads\":{\"id\":\"recheckBuiltRoads\"") && json.Contains("\"diagnosticTables\":{\"id\":\"diagnosticTables\""), "developer: the JSON holds both switches");
            Check(PanelDefaults.ForceInvalidShape && PanelDefaults.RecheckBuiltRoads && !PanelDefaults.DiagnosticTables, "developer: the player defaults");
            // The owner 2026-12-07: parking lots are a trial, off unless the player turns them on.
            Check(!PanelDefaults.ParkingLots && view.ParkingLots.Id == "parkingLots" && !view.ParkingLots.Checked && view.ParkingLots.Enabled
                && view.ParkingLots.Label == "[ ] Parking lots (trial)", "parking lots: off by default: " + view.ParkingLots.Label);
            Check(View(new PanelInput { ParkingLots = true }).ParkingLots.Checked && !busy.ParkingLots.Enabled && json.Contains("\"parkingLots\":{\"id\":\"parkingLots\""),
                "parking lots: shows its setting, disabled while generating, in the JSON");
            Check(!new PanelSettings().ParkingLots && PanelSettings.Parse(new PanelSettings { ParkingLots = true }.ToText()).ParkingLots, "parking lots: saved and read back");
            var parking = View(new PanelInput { Busy = true, Layers = new[] { Layer.Roads }, ParkingLots = true,
                Step = ImportStep.Parking, Progress = PanelTexts.ParkingProgress(120, 2400) });
            Check(parking.StepLine.Contains("Building parking lots") && parking.Progress == "Building parking lots: 120 of 2,400",
                "parking lots: shows the count with diagnostic tables off and the Climate Layer off");
            Check(ImportSteps.For(new[] { Layer.Roads }, false, parkingLots: true).SequenceEqual(new[] { ImportStep.Planning, ImportStep.Roads, ImportStep.Parking })
                && !ImportSteps.For(new[] { Layer.Climate }, false, parkingLots: true).Contains(ImportStep.Parking),
                "parking lots: its own step when Roads and the trial are selected");
        }

        /// <summary>Ticket #84: every option, simple and Advanced, has a tooltip of one or two sentences.</summary>
        private static void Tooltips()
        {
            PanelView view = View(new PanelInput { RoadBuilderPresent = true, RoadBuilderReason = string.Empty });
            var options = view.Layers.Concat(view.DetailLevels).Concat(view.TreeDensities).Concat(view.Smoothings)
                .Concat(new[] { view.ForceInvalidShape, view.RecheckBuiltRoads, view.DiagnosticTables, view.LeftHandTraffic, view.ParkingLots, view.MappedGroundPaint, view.RealSeaFloor, view.RoadBuilder, view.ScaleDown, view.ScaleUp, view.Import, view.Go })
                .Select(c => (c.Id, c.Tooltip))
                .Concat(new[] { "search", "place", "scale", "goTo" }.Select(k => (k, view.Tooltips.TryGetValue(k, out string tip) ? tip : string.Empty)))
                .ToArray();
            static int Sentences(string text) => text.Split(new[] { ". ", "? " }, StringSplitOptions.None).Length;
            foreach ((string id, string tip) in options)
                Check(tip.Length > 0 && tip.EndsWith(".") && Sentences(tip) <= 2 && tip.All(c => c < 128), "tooltips: " + id + " has one or two ASCII sentences: " + tip);
            Check(view.ForceInvalidShape.Tooltip == "Builds roads the game calls an invalid shape anyway, so the network stays whole; they are counted as rough. Off leaves them out.",
                "tooltips: forcing says what it does and what off does");
            Check(view.DiagnosticTables.Tooltip == "Writes large tables of the built roads, placement flags and road warnings to the reports folder. Only for finding faults.",
                "tooltips: the diagnostic tables say what they write");
            Check(view.Layers.Single(l => l.Id == "Rail").Tooltip == "Surface railway and tram tracks.", "tooltips: a Layer's own tooltip");
            Check(view.Layers.Select(l => l.Tooltip).Distinct().Count() == view.Layers.Count, "tooltips: each Layer has its own");
            Check(view.DetailLevels.All(d => d.Tooltip == view.DetailLevels[0].Tooltip) && view.Smoothings.All(s => s.Tooltip == view.Smoothings[0].Tooltip),
                "tooltips: the choices of one option share its tooltip");
            Check(view.ToJson().Contains("\"tooltip\":\"Surface railway and tram tracks.\""), "tooltips: the JSON carries a control's tooltip");
            Check(view.ToJson().Contains("\"tooltips\":{\"search\":"), "tooltips: the JSON carries the fields' tooltips");
        }

        /// <summary>Ticket #84: Road Detail and every Advanced option are remembered between game sessions; the place and the Scale are not.</summary>
        private static void RememberedSettings()
        {
            var defaults = new PanelSettings();
            Check(defaults.DetailLevel == DetailLevel.Streets && defaults.Layers.Count == 16 && defaults.ForceInvalidShape && defaults.RecheckBuiltRoads && !defaults.DiagnosticTables
                && defaults.TreeDensity == TreeDensity.Medium && defaults.Smoothing == Smoothing.Light && !defaults.WantRoadBuilder, "settings: the player defaults");
            string text = defaults.ToText();
            Check(text == "# World Engine panel settings. The place and the Scale are not saved.\n"
                + "detailLevel=Streets\nlayersOn=\nlayersOff=\ntreeDensity=Medium\nsmoothing=Light\nuseRoadBuilder=false\nforceInvalidShape=true\nrecheckBuiltRoads=true\ndiagnosticTables=false\nparkingLots=false\nmappedGroundPaint=true\nrealSeaFloor=true\nroadClasses=All\n",
                "settings: the defaults as saved: " + text);
            Check(!text.Contains("38.5449") && !text.ToLowerInvariant().Contains("scale=") && !text.Contains("latitude"), "settings: neither the place nor the Scale is saved");

            var changed = new PanelSettings
            {
                DetailLevel = DetailLevel.Everything, Layers = new[] { Layer.Terrain, Layer.Roads, Layer.Water }, TreeDensity = TreeDensity.Low, Smoothing = Smoothing.Strong,
                WantRoadBuilder = true, ForceInvalidShape = false, RecheckBuiltRoads = false, DiagnosticTables = true,
            };
            string saved = changed.ToText();
            Check(saved.Contains("\nlayersOff=RoadNames,TrafficControl,CulDeSacs,Trees,Ground,Roundabouts,Rail,NaturalResources,Paths,OutsideConnections,RoadUpgrades,Climate,Fences\n"),
                "settings: unchecked default Layers are saved: " + saved);
            PanelSettings loaded = PanelSettings.Parse(saved);
            Check(loaded.DetailLevel == DetailLevel.Everything && loaded.Layers.SequenceEqual(new[] { Layer.Terrain, Layer.Water, Layer.Roads })
                && loaded.TreeDensity == TreeDensity.Low && loaded.Smoothing == Smoothing.Strong && loaded.WantRoadBuilder && !loaded.ForceInvalidShape
                && !loaded.RecheckBuiltRoads && loaded.DiagnosticTables, "settings: a saved file loads back as it was");
            Check(loaded.ToText() == saved, "settings: loading and saving again changes nothing");

            var oldOptIns = PanelSettings.Parse("layersOn=TransitStops,Fences\nlayersOff=Trees");
            Check(oldOptIns.Layers.Contains(Layer.Fences) && !oldOptIns.Layers.Contains(Layer.TransitStops)
                && oldOptIns.ToText().Contains("\nlayersOn=\nlayersOff=Trees\n"),
                "settings: the saved Transit stops opt-in is ignored and other Layer choices are kept");
            PanelView transitOnly = View(new PanelInput { Latitude = "38.54", Longitude = "-121.74", Layers = new[] { Layer.TransitStops } });
            Check(!transitOnly.Import.Enabled, "settings: a legacy Transit stops selection alone cannot start an Import");
            var removedLayerOn = PanelSettings.Parse("layersOn=BuildingStandIns,Ground\nlayersOff=Trees\ndetailLevel=Everything");
            var removedLayerOff = PanelSettings.Parse("layersOn=Ground\nlayersOff=Trees,BuildingStandIns\ndetailLevel=Everything");
            foreach (PanelSettings legacy in new[] { removedLayerOn, removedLayerOff })
            {
                Check(legacy.Layers.Contains(Layer.Ground) && !legacy.Layers.Contains(Layer.Trees)
                    && !legacy.Layers.Any(layer => layer.ToString() == "BuildingStandIns") && legacy.DetailLevel == DetailLevel.Everything,
                    "settings: a retired Layer name is ignored and other saved settings are kept");
            }
            var surfaceOptOut = PanelSettings.Parse("layersOff=Fences\nmappedGroundPaint=false\nrealSeaFloor=false");
            var optOutRoundTrip = PanelSettings.Parse(surfaceOptOut.ToText());
            Check(!optOutRoundTrip.Layers.Contains(Layer.Fences) && !optOutRoundTrip.MappedGroundPaint && !optOutRoundTrip.RealSeaFloor,
                "settings: fences and both surface options can be turned off and stay off");

            Check(PanelSettings.Parse(null).ToText() == text && PanelSettings.Parse(string.Empty).ToText() == text && PanelSettings.Parse("not a settings file").ToText() == text,
                "settings: no file or an unreadable one gives the defaults");
            PanelSettings odd = PanelSettings.Parse("detailLevel=1\r\ntreeDensity=Huge\r\nsmoothing = Strong \r\nlayersOff=Roads,Tunnels\r\nforceInvalidShape=maybe\r\nlatitude=1\r\nscale=2\r\n");
            Check(odd.DetailLevel == DetailLevel.Streets, "settings: a number is not taken as a Detail level");
            Check(odd.TreeDensity == TreeDensity.Medium && odd.ForceInvalidShape, "settings: an unknown value keeps the default");
            Check(odd.Smoothing == Smoothing.Strong, "settings: spaces and Windows line ends are allowed");
            Check(odd.Layers.Count == 15 && !odd.Layers.Contains(Layer.Roads), "settings: an unknown Layer name is ignored");
        }

        /// <summary>A source that fails every fetch, as when the place search server is down.</summary>
        private sealed class NoDownloads : ISourceData
        {
            public System.Threading.Tasks.Task<SourceResponse> FetchAsync(DownloadRequestSpec request, System.Threading.CancellationToken token) =>
                System.Threading.Tasks.Task.FromResult(SourceResponse.Failed(null, "offline"));
        }

        private static void Idle()
        {
            PanelView view = View(AtDavis(new PanelInput { MapSizeMetres = 14336 }));
            Check(!view.Busy, "idle: not busy");
            Check(view.Import.Label == "Generate" && view.Import.Enabled && view.Import.Visible, "idle: Generate is enabled");
            Check(!view.Cancel.Visible, "idle: Cancel is hidden");
            Check(view.ScaleLabel == "1:1 (100%)", "idle: the Scale starts at 1:1 (100%): " + view.ScaleLabel);
            Check(view.WidthLine == "Real-world width: 14.3 km", "idle: the real-world width of a 14336 m map at 100%: " + view.WidthLine);
            Check(view.ScaleNote.Length == 0, "idle: no scale note at 100%");
            Check(view.ScaleDown.Enabled && view.ScaleUp.Enabled, "idle: both scale buttons are enabled at 100%");
            Check(!view.ToJson().Contains("suggestScale") && !view.ToJson().Contains("Suggest scale"), "idle: no Suggest scale button (ticket #92)");
            Check(view.Layers.Count == PanelDefaults.AllLayers.Count() && view.Layers.All(l => l.Enabled)
                && view.Layers.Where(l => l.Checked).Select(l => l.Id).SequenceEqual(PanelDefaults.Layers.Select(l => l.ToString())),
                "idle: all Layers are listed and the defaults are checked");
            Check(view.Layers.Single(l => l.Id == nameof(Layer.Fences)).Checked && view.Layers.All(l => l.Id != nameof(Layer.TransitStops)),
                "idle: fences default on and the Transit stops checkbox is absent");
            Check(view.Layers[0].Id == "Terrain" && view.Layers[0].Label == "[x] Terrain", "idle: the first Layer is Terrain: " + view.Layers[0].Label);
            Check(view.Layers.Single(l => l.Id == "RoadUpgrades").Label == "[x] Road upgrades", "idle: a Layer name is in player words");
            Check(view.Layers.Single(l => l.Id == "CulDeSacs").Label == "[x] Turning circles" && view.Layers.Single(l => l.Id == "TrafficControl").Label == "[x] Traffic lights and signs", "idle: Layer names the player knows");
            Check(view.DetailLevels.Select(d => d.Label).SequenceEqual(new[] { "Main roads", "Streets", "Everything" }), "idle: the three Detail levels");
            Check(view.DetailLevels.Single(d => d.Checked).Id == "Streets", "idle: Streets is the default Detail level");
            Check(view.Smoothings.Single(s => s.Checked).Id == "Light", "idle: Light is the default smoothing");
            Check(view.TreeDensities.Single(t => t.Checked).Id == "Medium", "idle: Medium is the default tree density");
            Check(view.ForceInvalidShape.Checked && view.ForceInvalidShape.Label == "[x] Force roads the game calls an invalid shape", "idle: forcing invalid shapes is on");
            Check(!view.RoadBuilder.Visible && view.RoadBuilderNote.Length == 0, "idle: nothing about Road Builder until it is found");
            Check(view.Progress.Length == 0 && view.Clock.Length == 0, "idle: no progress line and no clock");
            Check(view.Summary.Count == 0 && view.ReportPathLine.Length == 0 && !view.OpenReportFolder.Visible, "idle: no report");
            Check(View(new PanelInput()).Latitude.Length == 0 && View(new PanelInput()).Longitude.Length == 0, "idle: no place until one is chosen");

            Check(View(new PanelInput()).WidthLine == "Real-world width: unknown until a map is open", "no map: the width is unknown");

            PanelView smallest = View(new PanelInput { MapSizeMetres = 14336, ScalePercent = 25 });
            Check(smallest.ScaleLabel == "25%" && !smallest.ScaleDown.Enabled && smallest.ScaleUp.Enabled, "25%: the smaller scale button is disabled");
            Check(smallest.WidthLine == "Real-world width: 57.3 km", "25%: the real-world width is four times the map: " + smallest.WidthLine);
            Check(smallest.ScaleNote == "Below 100%: more of the place, more short streets lost, steeper slopes.", "25%: the note below 100%");
            PanelView largest = View(new PanelInput { MapSizeMetres = 14336, ScalePercent = 400 });
            Check(largest.ScaleUp.Enabled == false && largest.ScaleDown.Enabled, "400%: the larger scale button is disabled");
            Check(largest.ScaleNote == "Above 100%: fewer rough roads, less of the place, flatter terrain.", "400%: the note above 100%");
        }

        private static void AnImportRunning()
        {
            var input = new PanelInput
            {
                MapSizeMetres = 14336, Busy = true, Step = ImportStep.Roads, Progress = "Roads: 120 of 900 handed to the game, 3 refused for now (tried again at the end), 0 refused",
                Elapsed = TimeSpan.FromSeconds(75.9), RoadBuilderReason = string.Empty, WantRoadBuilder = true, RoadBuilderPresent = true,
            };
            PanelView view = View(input);
            Check(view.Busy, "running: busy");
            Check(!view.Import.Enabled, "running: Import is disabled");
            Check(view.Cancel.Visible && view.Cancel.Enabled && view.Cancel.Label == "Cancel", "running: Cancel is shown");
            Check(view.Progress.Length == 0, "running: the detailed step text (it says forced and refused) is not shown to players (in-game finding 8)");
            input.DiagnosticTables = true;
            Check(View(input).Progress == input.Progress, "running: the detailed step text with the diagnostic tables on");
            input.CancelRequested = true;
            Check(View(input).Progress == "Stopping at the next safe point...", "running: once Stop was pressed, it says it is stopping");
            input.CancelRequested = false;
            Check(view.Clock == "01:15", "running: the elapsed clock reads mm:ss: " + view.Clock);
            Check(View(new PanelInput { Busy = true, Elapsed = TimeSpan.FromMinutes(100) }).Clock == "100:00", "running: the minutes grow past 99");
            Check(!view.ScaleDown.Enabled && !view.ScaleUp.Enabled, "running: the Scale is disabled");
            Check(view.Layers.All(l => !l.Enabled) && view.DetailLevels.All(d => !d.Enabled) && view.TreeDensities.All(t => !t.Enabled)
                && view.Smoothings.All(s => !s.Enabled) && !view.ForceInvalidShape.Enabled && !view.RoadBuilder.Enabled, "running: every option is disabled");
            Check(view.Go.Enabled, "running: Go to still works");

            input.Refusal = ImportRefusal.MapNotEmpty;
            input.End = ImportEnd.Finished;
            Check(View(input).Progress == input.Progress, "running: the step text wins over an earlier refusal and ending");
        }

        /// <summary>A report with more Built entries than the panel lists.</summary>
        private static ImportReport SampleReport() => new ImportReport(new[]
        {
            new LayerReport(Layer.Roads, Enumerable.Range(1, 8).Select(i => new ReportEntry(Outcome.Built, "road " + i, string.Empty))
                .Concat(new[] { new ReportEntry(Outcome.Forced, "road f1", "invalid shape") })),
        });

        private static void AnImportFinished()
        {
            ImportReport report = SampleReport();
            var input = AtDavis(new PanelInput { MapSizeMetres = 14336, End = ImportEnd.Finished, Report = report, ReportPath = @"C:\reports\import-report-20261128-101500.txt", ReportFolder = @"C:\reports" });
            var model = new PanelModel();
            PanelView view = model.View(input);
            Check(!view.Busy && view.Import.Enabled && !view.Cancel.Visible, "finished: idle again, Import enabled, Cancel hidden");
            Check(view.Heading == "Finished" && view.Progress.Length == 0, "finished: one line, the heading Finished (in-game finding 5): " + view.Progress);
            Check(view.Clock.Length == 0, "finished: no clock");
            Check(view.Summary.SequenceEqual(new[] { "Roads: 8 built, 1 rough" }), "finished: the short summary replaces the report's entries: " + string.Join(" / ", view.Summary));
            Check(view.ReportPathLine == "Report saved as import-report-20261128-101500.txt", "finished: the saved report's file name only (in-game finding 3 and 4): " + view.ReportPathLine);
            input.ReportPath = "C:/Users/exampleuser/AppData/LocalLow/Colossal Order/Cities Skylines II/WorldEngine/reports\\import-report-20261128-101500.txt";
            Check(View(input).ReportPathLine == "Report saved as import-report-20261128-101500.txt", "finished: a path with both slashes shows the file name");
            Check(ReferenceEquals(model.View(input).Summary, view.Summary), "finished: the summary is made once per report");

            input.ReportPath = "The report could not be saved: disk full";
            input.ReportFolder = string.Empty;
            Check(View(input).ReportPathLine == "The report could not be saved: disk full", "finished: a failed save says why");

            var ended = new PanelInput { End = ImportEnd.CancelledWhilePlanning };
            PanelView noReport = View(ended);
            Check(noReport.Summary.Count == 0 && noReport.ReportPathLine.Length == 0, "an Import ended without a report shows none");
            Check(noReport.Progress == "Stopped before anything was built. Nothing changed on the map.", "cancelled while planning: its line");
        }

        /// <summary>Ticket #86: the summary, what to do next, the report folder and the known limits.</summary>
        private static void TheFinishedScreen()
        {
            var input = new PanelInput
            {
                End = ImportEnd.Finished, Report = SampleReport(), ReportPath = @"C:\reports\import-report-20261128-101500.txt", ReportFolder = @"C:\reports",
            };
            PanelView view = View(input);
            Check(view.Heading == "Finished", "finished screen: marked Finished: " + view.Heading);
            Check(view.Summary.Count >= 1 && view.Summary.Count <= 8 && view.Summary.Any(l => l.Contains("rough")) && !view.Summary.Any(l => l.Contains("orced")),
                "finished screen: at most eight summary lines, Forced read as rough");
            Check(view.Texts["nextSteps"] == "What to do next" && view.NextSteps.SequenceEqual(new[]
                {
                    "1. Name the map.",
                    "2. Save it.",
                    "3. Find it under New Game, Custom Maps.",
                }), "finished screen: what to do next: " + string.Join(" / ", view.NextSteps));
            Check(view.OpenReportFolder.Id == "openReportFolder" && view.OpenReportFolder.Label == "Open report folder"
                && view.OpenReportFolder.Visible && view.OpenReportFolder.Enabled, "finished screen: Open report folder, once the report is saved");
            input.ReportFolder = string.Empty;
            input.ReportPath = "The report could not be saved: disk full";
            Check(!View(input).OpenReportFolder.Visible, "finished screen: no Open report folder when the report could not be saved");

            Check(view.KnownLimitsFold.Id == "toggleKnownLimits" && view.KnownLimitsFold.Label == "+ Beta: known limits" && !view.KnownLimitsFold.Checked
                && view.KnownLimitLines.Count == 0, "finished screen: the known limits are collapsed");
            input.KnownLimitsOpen = true;
            PanelView open = View(input);
            Check(open.KnownLimitsFold.Label == "- Beta: known limits" && open.KnownLimitLines.SequenceEqual(new[]
                {
                    "Generating cannot be undone.",
                    "Some roads need the Anarchy mod to edit in a city.",
                    "Steep cities with stacked interchanges come out rough.",
                    "Tunnels are partial.",
                    "Rail is weak in dense cities.",
                }), "finished screen: the fixed list of known limits: " + string.Join(" / ", open.KnownLimitLines));
            Check(View(new PanelInput { KnownLimitsOpen = true }).KnownLimitLines.Count == 0, "known limits: only on the finished screen");

            PanelView failed = View(new PanelInput { End = ImportEnd.PlanningFailed, EndDetail = "the server is down" });
            Check(failed.Heading == "Failed" && failed.NextSteps.Count == 0 && failed.Summary.Count == 0, "failed: nothing was built, so no next steps");
            Check(View(new PanelInput { End = ImportEnd.AbandonedMapUnloaded }).Heading == "Abandoned", "abandoned: its heading");
            Check(View(new PanelInput()).Heading.Length == 0 && View(new PanelInput { Busy = true }).Heading.Length == 0, "no heading before an Import ends");
        }

        /// <summary>Ticket #87: Report a problem lists the zip's contents, then creates it on Create report.</summary>
        private static void ReportAProblem()
        {
            var input = new PanelInput { End = ImportEnd.Finished, Report = SampleReport(), ReportPath = @"C:\reports\r.txt", ReportFolder = @"C:\reports" };
            PanelView view = View(input);
            Check(view.Sections.Contains("problemReport") && view.Sections.ToList().IndexOf("problemReport") > view.Sections.ToList().IndexOf("report"),
                "report a problem: a part of the finished screen, after the report");
            Check(view.ReportProblem.Id == "reportProblem" && view.ReportProblem.Label == "Report a problem" && view.ReportProblem.Visible && view.ReportProblem.Enabled,
                "report a problem: the button on the finished screen");
            Check(view.ProblemReportContents.Count == 0 && !view.CreateProblemReport.Visible && !view.CancelProblemReport.Visible && view.ProblemReportLine.Length == 0,
                "report a problem: nothing listed before it is pressed");
            Check(!View(new PanelInput()).ReportProblem.Visible && !View(new PanelInput { Busy = true }).ReportProblem.Visible,
                "report a problem: only on the finished screen");
            Check(View(new PanelInput { End = ImportEnd.PlanningFailed, EndDetail = "down" }).ReportProblem.Visible, "report a problem: also when planning failed");

            input.ProblemReport = ProblemReport.Create(new ProblemReportInput
            {
                Settings = input, ReportText = "report", ReportJson = "{}", LogText = "log", GameVersion = "1.6.0f1",
                EnabledMods = new[] { "WorldEngine 0.0.1" }, UserNames = new[] { "exampleuser" }, Created = new DateTime(2026, 11, 28, 10, 15, 0),
            });
            input.ProblemReportStep = ProblemReportStep.Confirming;
            PanelView asking = View(input);
            Check(!asking.ReportProblem.Visible, "report a problem: the button hides while the contents are listed");
            Check(asking.ProblemReportContents.SequenceEqual(new[]
                {
                    "The zip will hold:",
                    "import-report.txt: the report",
                    "import-report.json: the report as data",
                    "worldengine-log.txt: the World Engine log of the last run",
                    "settings-and-versions.txt: the settings used, the mod and game versions and the enabled mods",
                    "Your Windows user name is taken out of every path. Nothing is uploaded.",
                }), "report a problem: the zip's contents before it is made: " + string.Join(" / ", asking.ProblemReportContents));
            Check(asking.CreateProblemReport.Id == "createProblemReport" && asking.CreateProblemReport.Label == "Create report" && asking.CreateProblemReport.Visible
                && asking.CreateProblemReport.Enabled, "report a problem: Create report");
            Check(asking.CancelProblemReport.Id == "cancelProblemReport" && asking.CancelProblemReport.Label == "Cancel" && asking.CancelProblemReport.Visible
                && asking.CancelProblemReport.Enabled, "report a problem: Cancel");

            input.ProblemReportStep = ProblemReportStep.Created;
            input.ProblemReportDetail = @"C:\reports\worldengine-problem-20261128-101500.zip";
            PanelView created = View(input);
            Check(created.ProblemReportContents.Count == 0 && !created.CreateProblemReport.Visible && !created.CancelProblemReport.Visible && !created.ReportProblem.Visible,
                "report a problem: once created, no list and no buttons");
            Check(created.ProblemReportLine == "Report zip saved as worldengine-problem-20261128-101500.zip in the folder that opened. Describe the problem in the GitHub issue that opened and attach the zip.",
                "report a problem: the created line names the file only (in-game finding 3): " + created.ProblemReportLine);
            foreach (ProblemReportStep busy in new[] { ProblemReportStep.Preparing, ProblemReportStep.Creating })
            {
                input.ProblemReportStep = busy;
                PanelView working = View(input);
                Check(working.ProblemReportLine == "Creating the report..." && !working.ReportProblem.Visible && !working.CreateProblemReport.Visible,
                    "report a problem: while its files are read and written off the game's thread (" + busy + ")");
            }

            input.ProblemReportStep = ProblemReportStep.Failed;
            input.ProblemReportDetail = "disk full";
            PanelView failed = View(input);
            Check(failed.ProblemReportLine == "The report zip could not be created: disk full" && failed.ReportProblem.Visible,
                "report a problem: a failure says why and offers the button again");

            string json = asking.ToJson();
            Check(json.Contains("\"reportProblem\":{") && json.Contains("\"problemReportContents\":[\"The zip will hold:\"") && json.Contains("\"createProblemReport\":{")
                && json.Contains("\"cancelProblemReport\":{") && json.Contains("\"problemReportLine\":\"\""), "report a problem: in the JSON");
            Check(asking.ProblemReportContents.Concat(new[] { created.ProblemReportLine, failed.ProblemReportLine, asking.ReportProblem.Label }).All(l => l.All(c => c < 128)),
                "report a problem: its texts are ASCII");
        }

        /// <summary>Ticket #86: a confirmed Cancel ends on the same screen, marked Stopped, with what was and was not built.</summary>
        private static void TheStoppedScreen()
        {
            ImportReport report = new ImportReport(new[]
            {
                new LayerReport(Layer.Terrain, new[] { new ReportEntry(Outcome.Built, "heightmap", string.Empty) }),
                new LayerReport(Layer.Roads, new[] { new ReportEntry(Outcome.Built, "roads", string.Empty, 300), new ReportEntry(Outcome.Forced, "road f1", "invalid shape") }),
                new LayerReport(Layer.Trees, new[] { new ReportEntry(Outcome.Built, "trees", string.Empty, 4000) }),
            }).WithLayerNotApplied(Layer.Trees, "the Import was cancelled before this Layer was applied");
            var input = new PanelInput
            {
                End = ImportEnd.Cancelled, EndDetail = PanelTexts.AppliedLayers(new[] { Layer.Terrain, Layer.Roads }, Layer.Roads),
                Report = report, ReportPath = @"C:\reports\r.txt", ReportFolder = @"C:\reports",
            };
            PanelView view = View(input);
            Check(view.State == PanelState.Finished && view.Heading == "Stopped", "stopped: the finished screen, marked Stopped");
            Check(view.Sections.SequenceEqual(View(new PanelInput { End = ImportEnd.Finished, Report = report }).Sections), "stopped: the same parts as a finished Import");
            Check(view.Progress == "Built before stopping: Terrain, Roads (partly). The map is partly built; start a new empty map to try again.",
                "stopped: the ending names what was built and that the map is partly built: " + view.Progress);
            Check(view.Summary.SequenceEqual(new[] { "Built in full: Terrain", "Roads: 300 built, 1 rough", "Not built: Trees" }),
                "stopped: the summary says what was and was not built: " + string.Join(" / ", view.Summary));
            Check(view.NextSteps.Count == 0 && view.OpenReportFolder.Visible, "stopped: no advice to save a partly built map; the report folder as when finished (spec review, wrong 1)");
            PanelView planning = View(new PanelInput { End = ImportEnd.CancelledWhilePlanning });
            Check(planning.Heading == "Stopped" && planning.NextSteps.Count == 0 && planning.Summary.Count == 0, "stopped while planning: marked Stopped; nothing was built");
            Check(View(new PanelInput { End = ImportEnd.CancelledBeforePlanning }).Heading == "Stopped", "stopped before planning: marked Stopped");
        }

        /// <summary>Ticket #94: the finished screen counts the built roads the game would refuse to change in a city.</summary>
        private static void RoadsThatNeedAnarchy()
        {
            var input = new PanelInput { End = ImportEnd.Finished, Report = SampleReport(), RoadCheck = new RoadCheckResult(120, 120, 3) };
            PanelView view = View(input);
            Check(view.RoadsNeedingAnarchyLine == "Roads you can't change in a city without the Anarchy mod: 3 of 120 (3%)",
                "anarchy: the line from the check of built roads: " + view.RoadsNeedingAnarchyLine);
            Check(view.RoadsNeedingAnarchyTooltip.Contains("too close together or misshapen") && view.RoadsNeedingAnarchyTooltip.Contains("Anarchy"),
                "anarchy: the tooltip says why the game rejects the edits: " + view.RoadsNeedingAnarchyTooltip);
            Check(View(new PanelInput { End = ImportEnd.Finished, Report = SampleReport(), RoadCheck = new RoadCheckResult(5000, 5000, 3) }).RoadsNeedingAnarchyLine
                == "Roads you can't change in a city without the Anarchy mod: 3 of 5000 (<1%)", "anarchy: a few in many is not shown as 0%");
            Check(View(new PanelInput { End = ImportEnd.Finished, Report = SampleReport(), RoadCheck = new RoadCheckResult(80, 80, 0) }).RoadsNeedingAnarchyLine
                == "Roads you can't change in a city without the Anarchy mod: 0 of 80 (0%)", "anarchy: none refused");

            PanelView early = View(new PanelInput { End = ImportEnd.Finished, Report = SampleReport(), RoadCheck = new RoadCheckResult(120, 500, 3) });
            Check(early.RoadsNeedingAnarchyLine == "Roads you can't change in a city without the Anarchy mod: 3 of 120 (3%); stopped early after 120 of 500 road pieces",
                "anarchy: a check stopped early says so: " + early.RoadsNeedingAnarchyLine);
            Check(View(new PanelInput { End = ImportEnd.Finished, Report = SampleReport(), RoadCheck = new RoadCheckResult(0, 500, 0) }).RoadsNeedingAnarchyLine
                == "Roads you can't change in a city without the Anarchy mod: not known; stopped before any of 500 road pieces was checked", "anarchy: stopped before any piece");

            PanelView notRun = View(new PanelInput { End = ImportEnd.Finished, Report = SampleReport() });
            Check(notRun.RoadsNeedingAnarchyLine.Length == 0 && notRun.RoadsNeedingAnarchyTooltip.Length == 0, "anarchy: no line when the check did not run");
            Check(View(new PanelInput { End = ImportEnd.Finished, Report = SampleReport(), RoadCheck = new RoadCheckResult(0, 0, 0) }).RoadsNeedingAnarchyLine.Length == 0,
                "anarchy: no line when no road was built");
            Check(View(new PanelInput { End = ImportEnd.Cancelled, Report = SampleReport(), RoadCheck = new RoadCheckResult(40, 120, 3) }).RoadsNeedingAnarchyLine
                == "Roads you can't change in a city without the Anarchy mod: 3 of 40 (8%); stopped early after 40 of 120 road pieces",
                "anarchy: a check stopped by a Cancel says so on the Stopped screen (spec review, missing 3)");
            Check(View(new PanelInput { End = ImportEnd.Cancelled, Report = SampleReport() }).RoadsNeedingAnarchyLine.Length == 0, "anarchy: no line when stopped before the check");
            Check(View(new PanelInput { End = ImportEnd.CancelledWhilePlanning, RoadCheck = new RoadCheckResult(40, 120, 3) }).RoadsNeedingAnarchyLine.Length == 0, "anarchy: no line when nothing was built");
            Check(View(new PanelInput { Busy = true, RoadCheck = new RoadCheckResult(120, 120, 3) }).RoadsNeedingAnarchyLine.Length == 0, "anarchy: no line while generating");

            var said = new[] { view.RoadsNeedingAnarchyLine, view.RoadsNeedingAnarchyTooltip, early.RoadsNeedingAnarchyLine, PanelTexts.RoadCheckProgress(10, 120, 3) };
            Check(said.All(t => t.IndexOf("re-check", StringComparison.OrdinalIgnoreCase) < 0 && t.IndexOf("recheck", StringComparison.OrdinalIgnoreCase) < 0),
                "anarchy: the player never reads re-check");
            Check(said.All(t => t.All(c => c < 128)), "anarchy: its texts are ASCII");
            Check(PanelTexts.RoadCheckProgress(10, 120, 3) == "Checking built roads: 10 of 120, 3 the game would refuse now", "anarchy: the check's progress line");

            using var document = System.Text.Json.JsonDocument.Parse(view.ToJson());
            Check(document.RootElement.GetProperty("roadsNeedingAnarchyLine").GetString() == view.RoadsNeedingAnarchyLine
                && document.RootElement.GetProperty("roadsNeedingAnarchyTooltip").GetString() == view.RoadsNeedingAnarchyTooltip, "anarchy: the JSON carries the line and its tooltip");
        }

        /// <summary>Ticket #86: Cancel asks first; the question is answered with Stop or Keep generating.</summary>
        private static void CancelAsksFirst()
        {
            var input = new PanelInput { Busy = true };
            PanelView running = View(input);
            Check(running.Cancel.Visible && running.CancelQuestion.Length == 0 && !running.ConfirmCancel.Visible && !running.KeepImporting.Visible,
                "cancel: no question until Cancel is pressed");
            input.ConfirmingCancel = true;
            PanelView asking = View(input);
            Check(asking.CancelQuestion == "Stop generating? The map will be left partly built and cannot be continued.", "cancel: the question: " + asking.CancelQuestion);
            Check(!asking.Cancel.Visible && asking.ConfirmCancel.Visible && asking.ConfirmCancel.Enabled && asking.ConfirmCancel.Label == "Stop"
                && asking.KeepImporting.Visible && asking.KeepImporting.Enabled && asking.KeepImporting.Label == "Keep generating", "cancel: Stop or Keep generating");
            Check(asking.State == PanelState.Importing && asking.Progress == input.Progress, "cancel: the Import goes on while the question is open");
            input.ConfirmingCancel = false;
            input.CancelRequested = true;
            PanelView stopping = View(input);
            Check(!stopping.Cancel.Visible && stopping.CancelQuestion.Length == 0 && !stopping.ConfirmCancel.Visible, "cancel: once confirmed, no Cancel and no question");
            Check(View(new PanelInput { ConfirmingCancel = true, End = ImportEnd.Finished }).CancelQuestion.Length == 0, "cancel: no question once the Import ended");
        }

        private static void ARefusedSecondImport()
        {
            var input = AtDavis(new PanelInput
            {
                MapSizeMetres = 14336, End = ImportEnd.Finished, Report = SampleReport(), ReportPath = @"C:\reports\report.txt", ReportFolder = @"C:\reports", Refusal = ImportRefusal.MapNotEmpty,
            });
            PanelView view = View(input);
            Check(view.Progress == "This map already has roads or trees. Start a new empty map to generate here.", "refused: the map is not empty: " + view.Progress);
            Check(view.Summary.Count > 0 && view.ReportPathLine == "Report saved as report.txt", "refused: the first Import's report stays shown");
            Check(!view.Busy && view.Import.Enabled, "refused: still idle, Generate can be pressed again");
            Check(view.Texts["emptyMapLine"] == "Needs a new empty map. Generating cannot be undone.", "refused: the empty-map line stays");
        }

        private static void OtherEndsAndRefusals()
        {
            string Refused(ImportRefusal refusal, string detail = "") => View(new PanelInput { Refusal = refusal, RefusalDetail = detail }).Progress;
            string Ended(ImportEnd end, string detail = "") => View(new PanelInput { End = end, EndDetail = detail }).Progress;
            Check(Refused(ImportRefusal.BadCoordinates) == "Enter latitude (-90 to 90) and longitude (-180 to 180) in decimal degrees, for example 38.5449 and -121.7405.", "refusal: bad coordinates");
            Check(Refused(ImportRefusal.ScaleNotANumber) == "The scale is not a number.", "refusal: the scale is not a number");
            Check(Refused(ImportRefusal.NoMapSize) == "The map size could not be read from the game. Open a map in the Map Editor first.", "refusal: no map size");
            Check(Refused(ImportRefusal.NoLayer) == "Choose at least one thing to build.", "refusal: no Layer");
            Check(Refused(ImportRefusal.OutOfRange, "The scale must be between 25% and 400% (1:1 is 100%).") == "The scale must be between 25% and 400% (1:1 is 100%).", "refusal: the request's own message");
            Check(Ended(ImportEnd.CancelledBeforePlanning) == "Stopped before anything was built. Nothing changed on the map.", "end: cancelled before planning");
            Check(Ended(ImportEnd.PlanningFailed, "the server is down") == "The plan could not be worked out: the server is down", "end: planning failed");
            Check(Ended(ImportEnd.Cancelled, PanelTexts.AppliedLayers(new[] { Layer.Terrain, Layer.RoadNames }, Layer.RoadNames))
                == "Built before stopping: Terrain, Road names (partly). The map is partly built; start a new empty map to try again.", "end: cancelled while applying, Layers in player words");
            Check(PanelTexts.AppliedLayers(new Layer[0], null) == "nothing", "end: cancelled before anything was applied");
            Check(Ended(ImportEnd.AbandonedMapUnloaded) == "Stopped: the map was unloaded before generating finished.", "end: abandoned on map unload");
            Check(Ended(ImportEnd.AbandonedShutDown) == "Stopped: the game shut World Engine down.", "end: abandoned on shut down");
            // The saved report's header, the log and the problem report keep the Import's own words.
            Check(PanelTexts.ReportEndLine(ImportEnd.Finished, string.Empty) == "Import finished"
                && PanelTexts.ReportEndLine(ImportEnd.PlanningFailed, "down") == "Import failed while planning: down", "end: the report's header keeps its words");
            Check(View(new PanelInput()).Progress.Length == 0, "no Import yet: no progress line");
        }

        private static void ImportNeedsALayer()
        {
            PanelView none = View(new PanelInput { Layers = new Layer[0] });
            Check(!none.Import.Enabled && none.Layers.All(l => !l.Checked && l.Label.StartsWith("[ ] ")), "no Layer checked: Import is disabled");
            PanelView water = View(AtDavis(new PanelInput { Layers = new[] { Layer.Water } }));
            Check(water.Import.Enabled && water.Layers.Single(l => l.Checked).Id == "Water", "one Layer checked: Import is enabled");
        }

        /// <summary>Ticket #88: Road Builder is optional; the game's own roads are the default, and without Road Builder nothing mentions it.</summary>
        private static void RoadBuilder()
        {
            const string label = "Use Road Builder roads (more accurate; the map then needs Road Builder and World Engine to load)";
            string[] allGroups = { "area", "build", "look", "roads", "developer" };
            Check(!PanelDefaults.WantRoadBuilder && !new PanelInput().WantRoadBuilder && !new PanelSettings().WantRoadBuilder, "Road Builder: off by default");

            var usable = new PanelInput { RoadBuilderPresent = true, RoadBuilderReason = string.Empty, AdvancedOpen = true, OpenGroups = allGroups };
            PanelView off = View(usable);
            Check(off.RoadBuilder.Visible && off.RoadBuilder.Enabled && !off.RoadBuilder.Checked && off.RoadBuilder.Label == "[ ] " + label,
                "Road Builder usable: the option is shown, enabled and off by default: " + off.RoadBuilder.Label);
            Check(off.AdvancedGroups.Single(g => g.Toggle.Id == "roads").Sections.SequenceEqual(new[] { "leftHandTraffic", "roadClasses", "roadBuilder", "parkingLots" }), "Road Builder usable: under Advanced, Roads");
            Check(off.RoadBuilderNote.Length == 0, "Road Builder usable: no note under the option");
            Check(!PanelModel.UsesRoadBuilder(usable), "Road Builder usable but off: the Import uses the game's own roads");
            usable.WantRoadBuilder = true;
            PanelView on = View(usable);
            Check(on.RoadBuilder.Checked && on.RoadBuilder.Label == "[x] " + label, "Road Builder usable and on: the option is checked");
            Check(PanelModel.UsesRoadBuilder(usable), "Road Builder usable and on: the Import asks for Road Builder types");
            Check(!View(new PanelInput { RoadBuilderPresent = true, RoadBuilderReason = string.Empty, WantRoadBuilder = true, Busy = true }).RoadBuilder.Enabled,
                "Road Builder: the option is disabled while generating");

            var unusable = new PanelInput { RoadBuilderPresent = true, RoadBuilderReason = "Road Builder 0.9.0 is unsupported (requires 0.8.x).", WantRoadBuilder = true };
            PanelView old = View(unusable);
            Check(old.RoadBuilder.Visible && !old.RoadBuilder.Enabled && !old.RoadBuilder.Checked, "Road Builder present but unusable: the option is shown, off and disabled");
            Check(old.RoadBuilderNote == "Road Builder 0.9.0 is unsupported (requires 0.8.x).", "Road Builder present but unusable: the note says why");
            Check(!PanelModel.UsesRoadBuilder(unusable), "Road Builder present but unusable: the Import uses the game's own roads");

            // Absent, with "on" remembered from a session that had Road Builder: neither shown nor applied.
            PanelSettings remembered = PanelSettings.Parse("useRoadBuilder=true\n");
            Check(remembered.WantRoadBuilder, "Road Builder: a saved on is read");
            var absent = new PanelInput { RoadBuilderPresent = false, RoadBuilderReason = string.Empty, WantRoadBuilder = remembered.WantRoadBuilder, AdvancedOpen = true, OpenGroups = allGroups };
            PanelView gone = View(absent);
            Check(!gone.RoadBuilder.Visible && !gone.RoadBuilder.Checked && !gone.RoadBuilder.Enabled, "Road Builder absent: the option is hidden");
            Check(gone.AdvancedGroups.Single(g => g.Toggle.Id == "roads").Sections.SequenceEqual(new[] { "leftHandTraffic", "roadClasses", "parkingLots" }),
                "Road Builder absent: traffic side remains available: " + string.Join(",", gone.AdvancedGroups.Single(g => g.Toggle.Id == "roads").Sections));
            Check(!PanelModel.UsesRoadBuilder(absent), "Road Builder absent: a saved on is not applied");
            Check(!View(new PanelInput { RoadBuilderReason = PanelTexts.CheckingRoadBuilder, WantRoadBuilder = true }).RoadBuilder.Visible
                && !PanelModel.UsesRoadBuilder(new PanelInput { WantRoadBuilder = true }), "Road Builder not checked yet: hidden and not applied");
            foreach (PanelInput input in new[]
            {
                absent,
                new PanelInput { RoadBuilderPresent = false, WantRoadBuilder = true, Busy = true, Progress = "Roads: downloading" },
                new PanelInput { RoadBuilderPresent = false, WantRoadBuilder = true, End = ImportEnd.Finished, Report = SampleReport(), KnownLimitsOpen = true, ReportPath = "r.txt", ReportFolder = "C:\\r" },
                AtDavis(new PanelInput { RoadBuilderPresent = false, WantRoadBuilder = true, MapSizeMetres = 14336, PlaceCheck = CheckOfDavis(Advice120()) }),
            })
            {
                string json = View(input).ToJson();
                Check(!json.Contains("Road Builder") && !json.Contains("RoadBuilder ") && !json.ToLowerInvariant().Contains("vanilla"),
                    "Road Builder absent: no text in the panel mentions it (" + View(input).State + ")");
            }

            Check(!PanelSettings.Parse(null).WantRoadBuilder && !PanelSettings.Parse("useRoadBuilder=maybe\n").WantRoadBuilder
                && !PanelSettings.Parse("detailLevel=Everything\n").WantRoadBuilder && !PanelSettings.Parse("useRoadBuilder=\n").WantRoadBuilder,
                "Road Builder: a missing or unreadable saved value means off");

            Check(PanelTexts.PreparingRoadBuilder == "Preparing the Road Builder roads", "Road Builder: the line while its types are checked");
            Check(PanelTexts.RoadBuilderPiecesBuilt(new[] { ("Two-lane street", 12), ("Alley", 3) }) == "Road Builder road pieces built: 15 (Two-lane street: 12, Alley: 3).",
                "Road Builder report: the pieces built");
            Check(PanelTexts.RoadBuilderPiecesBuilt(new (string, int)[0]) == "Road Builder road pieces built: 0.", "Road Builder report: none built");
            Check(PanelTexts.RoadBuilderNeededToLoad == "This map needs Road Builder and World Engine to load these roads.", "Road Builder report: what the map needs");
            Check(PanelTexts.RoadBuilderNotUsed == "Road Builder roads were chosen but none could be prepared; the game's own roads were used.",
                "Road Builder report: chosen but not used");
        }

        /// <summary>
        /// A recommendation of 120%: 15 of 100 street pieces too short at 100%, 11 at 110%, 7 at 120%.
        /// A piece needs the scale of its minimum length over its real length.
        /// </summary>
        private static ScaleAdvice Advice120() => ScaleAdvice.FromPieces(Pieces((85, 0.5), (4, 1.05), (4, 1.15), (7, 2)))!;

        private static (double RealMetres, double MinimumMetres)[] Pieces(params (int Count, double Needed)[] groups) =>
            groups.SelectMany(g => Enumerable.Repeat((100d, 100d * g.Needed), g.Count)).ToArray();

        /// <summary>A place check of the default place on a 14336 m map.</summary>
        private static PlaceCheck CheckOfDavis(ScaleAdvice? advice, string failure = "") =>
            new PlaceCheck(PlaceCheck.Key("38.5449", "-121.7405", DetailLevel.Streets, 14336), advice, failure);

        /// <summary>Ticket #92: the suggested Scale is advice; Use sets it, nothing moves it by itself.</summary>
        private static void ScaleSuggestion()
        {
            var input = AtDavis(new PanelInput { MapSizeMetres = 14336, PlaceCheck = CheckOfDavis(Advice120()) });
            PanelView view = View(input);
            Check(view.SuggestionLine == "Suggested: 120%", "suggestion: the line names the suggested Scale: " + view.SuggestionLine);
            Check(view.UseSuggestion.Id == "useSuggestion" && view.UseSuggestion.Label == "Use" && view.UseSuggestion.Visible && view.UseSuggestion.Enabled,
                "suggestion: Use is shown and enabled");
            Check(view.SuggestionTooltip == "At 100% about 15% of the street pieces between junctions are too short for the game; at 120% about 7%."
                + " A larger Scale shows less of the place (69% of the area at 120%) and flatter terrain.", "suggestion: the tooltip says why: " + view.SuggestionTooltip);
            Check(view.ScaleLabel == "1:1 (100%)", "suggestion: the Scale stays at 100% until Use is pressed");
            Check(PanelModel.ScaleAfterUse(input) == 120, "suggestion: Use sets the Scale to the suggestion");
            Check(view.Sections.Contains("scale") && view.ToJson().Contains("\"useSuggestion\":{\"id\":\"useSuggestion\""), "suggestion: on the simple screen, in the JSON");

            input.ScalePercent = 120;
            PanelView same = View(input);
            Check(same.SuggestionLine.Length == 0 && !same.UseSuggestion.Visible && same.SuggestionTooltip.Length == 0, "suggestion: none when it equals the Scale");
            Check(PanelModel.ScaleAfterUse(input) == 120, "suggestion: Use then leaves the Scale");

            var oneToOne = AtDavis(new PanelInput { MapSizeMetres = 14336, ScalePercent = 150, PlaceCheck = CheckOfDavis(ScaleAdvice.FromPieces(Pieces((95, 0.5), (5, 2)))) });
            PanelView back = View(oneToOne);
            Check(back.SuggestionLine == "Suggested: 100%" && back.UseSuggestion.Visible, "suggestion: 100% is suggested when the Scale was moved away from it");
            Check(back.SuggestionTooltip == "At 100% about 5% of the street pieces between junctions are too short for the game, few enough."
                + " A larger Scale would show less of the place and flatter terrain.", "suggestion: the tooltip at 100%: " + back.SuggestionTooltip);
            Check(PanelModel.ScaleAfterUse(oneToOne) == 100, "suggestion: Use goes back to 100%");

            var dense = AtDavis(new PanelInput { MapSizeMetres = 14336, PlaceCheck = CheckOfDavis(ScaleAdvice.FromPieces(Pieces((50, 0.5), (50, 2)))) });
            Check(View(dense).SuggestionLine == "Suggested: 150%" && View(dense).SuggestionTooltip == "At 100% about 50% of the street pieces between junctions are too short for the game;"
                + " even at 150% about 50% are (a dense street grid). A larger Scale shows less of the place (44% of the area at 150%) and flatter terrain.",
                "suggestion: a dense street grid: " + View(dense).SuggestionTooltip);

            Check(View(new PanelInput { MapSizeMetres = 14336, PlaceCheck = CheckOfDavis(Advice120()), Latitude = "37.7749", Longitude = DavisLongitude }).SuggestionLine.Length == 0,
                "suggestion: a check of another place is not shown");
            Check(View(AtDavis(new PanelInput { MapSizeMetres = 14336, PlaceCheck = CheckOfDavis(Advice120()), DetailLevel = DetailLevel.Everything })).SuggestionLine.Length == 0,
                "suggestion: a check for another Road Detail is not shown");
            Check(View(new PanelInput { MapSizeMetres = 14336, PlaceCheck = CheckOfDavis(Advice120()), Latitude = " 38.5449 ", Longitude = DavisLongitude }).SuggestionLine == "Suggested: 120%",
                "suggestion: spaces around the place do not matter");
            Check(View(AtDavis(new PanelInput { MapSizeMetres = 14336, PlaceCheck = CheckOfDavis(Advice120()), Busy = true })).UseSuggestion.Enabled == false, "suggestion: Use is disabled while generating");
            Check(View(new PanelInput()).SuggestionLine.Length == 0 && !View(new PanelInput()).UseSuggestion.Visible, "suggestion: none before a check ended");
            Check(PanelModel.ScaleAfterUse(AtDavis(new PanelInput { ScalePercent = 110 })) == 110, "suggestion: Use without a suggestion leaves the Scale");
        }

        /// <summary>Ticket #92: the place check runs by itself and never blocks Generate.</summary>
        private static void PlaceCheckLine()
        {
            PanelView checking = View(AtDavis(new PanelInput { MapSizeMetres = 14336, Checking = true }));
            Check(checking.CheckLine == "Checking this place...", "check: the line while it runs: " + checking.CheckLine);
            Check(checking.Import.Enabled, "check: Generate works while the place is checked");
            Check(checking.SuggestionLine.Length == 0, "check: no suggestion while it runs");
            Check(PanelModel.ImportPayload(AtDavis(new PanelInput { Checking = true, ScalePercent = 110 })) == "38.5449|-121.7405|1.1", "check: Generate before the check ends uses the current Scale");
            Check(View(AtDavis(new PanelInput { MapSizeMetres = 14336 })).CheckLine.Length == 0, "check: no line before a check runs");
            PanelView failed = View(AtDavis(new PanelInput { MapSizeMetres = 14336, PlaceCheck = CheckOfDavis(null, "the road servers are busy") }));
            Check(failed.CheckLine == "This place could not be checked: the road servers are busy." && failed.SuggestionLine.Length == 0, "check: why it found nothing: " + failed.CheckLine);
            Check(View(AtDavis(new PanelInput { MapSizeMetres = 14336, PlaceCheck = CheckOfDavis(null) })).CheckLine.Length == 0, "check: a check that was not possible shows nothing");
            Check(View(AtDavis(new PanelInput { MapSizeMetres = 14336, PlaceCheck = CheckOfDavis(Advice120()) })).CheckLine.Length == 0, "check: no check line once a suggestion is in");
            Check(!View(AtDavis(new PanelInput { MapSizeMetres = 14336, Busy = true, Checking = true })).Sections.Contains("scale"), "check: not shown while generating");
            Check(PlaceCheck.Key(" 38.5 ", "-121.7", DetailLevel.Everything, 14336.4) == "38.5|-121.7|Everything|14336", "check: what a check is for: the place, the Road Detail and the map size");
        }

        /// <summary>When the check starts and is cancelled (ticket #92).</summary>
        private static void PlaceCheckTiming()
        {
            var t0 = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
            var schedule = new PlaceCheckSchedule();
            Check(schedule.Next("a", true, t0) == PlaceCheckStep.Cancel, "schedule: a first place drops whatever ran before");
            Check(schedule.Next("a", true, t0.AddSeconds(0.5)) == PlaceCheckStep.Wait, "schedule: waits while the place may still be typed");
            Check(schedule.Next("a", true, t0 + PlaceCheckSchedule.Settle) == PlaceCheckStep.Start, "schedule: starts once the place stayed for the settle time");
            Check(schedule.Next("a", true, t0.AddSeconds(5)) == PlaceCheckStep.Wait, "schedule: one check per place");
            Check(schedule.Next("b", true, t0.AddSeconds(6)) == PlaceCheckStep.Cancel, "schedule: another place cancels the running check");
            Check(schedule.Next("b", true, t0.AddSeconds(6.5)) == PlaceCheckStep.Wait && schedule.Next("b", true, t0.AddSeconds(7)) == PlaceCheckStep.Start,
                "schedule: and starts its own check");
            Check(schedule.Next("b", false, t0.AddSeconds(8)) == PlaceCheckStep.Cancel, "schedule: an Import starting cancels the running check");
            Check(schedule.Next("b", false, t0.AddSeconds(9)) == PlaceCheckStep.Wait, "schedule: no check while an Import runs or its ending is shown");
            Check(schedule.Next("b", true, t0.AddSeconds(60)) == PlaceCheckStep.Start, "schedule: back to choosing, the place is checked again");
            schedule.Finished();
            Check(schedule.Next("b", false, t0.AddSeconds(61)) == PlaceCheckStep.Wait && schedule.Next("b", true, t0.AddSeconds(62)) == PlaceCheckStep.Wait,
                "schedule: a finished check is kept through an Import");
            schedule.Forget();
            Check(schedule.Next("b", true, t0.AddSeconds(63)) == PlaceCheckStep.Cancel && schedule.Next("b", true, t0.AddSeconds(64)) == PlaceCheckStep.Start,
                "schedule: forgotten (a map is loading), the place is checked again");
        }

        private static void ScaleSteps()
        {
            Check(PanelModel.ScaleSteps.SequenceEqual(new[] { 25, 50, 75, 100, 110, 120, 130, 150, 200, 300, 400 }), "scale: the steps as before");
            Check(PanelModel.StepScale(100, 1) == 110 && PanelModel.StepScale(100, -1) == 75, "scale: one step up and down from 100%");
            Check(PanelModel.StepScale(25, -1) == 25 && PanelModel.StepScale(400, 1) == 400, "scale: the ends hold");
            Check(View(new PanelInput { ScalePercent = 120 }).ScaleLabel == "120%", "scale: a Scale other than 1:1 reads as a percentage");
        }

        private static void Payloads()
        {
            Check(PanelModel.ImportPayload(AtDavis(new PanelInput())) == "38.5449|-121.7405|1", "payload: Import at 1:1");
            Check(PanelModel.ImportPayload(new PanelInput { Latitude = "37.7749", Longitude = "-122.4194", ScalePercent = 110 }) == "37.7749|-122.4194|1.1", "payload: Import at 110%");
        }

        private static void GoTo()
        {
            var input = AtDavis(new PanelInput { ScalePercent = 150, GoToStatus = "Camera at somewhere" });
            Check(PanelModel.GoToPayload("|", input) == "38.5449|-121.7405|38.5449|-121.7405|1.5", "go to: empty fields mean the Import centre");
            Check(PanelModel.GoToPayload(" 38.55 | -121.70 ", input) == "38.55|-121.70|38.5449|-121.7405|1.5", "go to: typed fields are trimmed");
            Check(PanelModel.GoToPayload("38.55|", input) == "38.55|-121.7405|38.5449|-121.7405|1.5", "go to: one empty field uses the centre's");
            input.GoToTargets = new[] { new GoToTarget("Map centre", 38.5449, -121.7405, 0, 0), new GoToTarget("Putah Creek", 38.52, -121.8, 10, 20) };
            PanelView view = View(input);
            Check(view.GoToTargets.Count == 2 && view.GoToTargets[1].Name == "Putah Creek" && view.GoToTargets[1].Latitude == "38.520000"
                && view.GoToTargets[1].Longitude == "-121.800000", "go to: the quick targets with six decimals");
            Check(view.GoToStatus == "Camera at somewhere", "go to: the status line is passed through");
            // Ticket #96: one box for a street, a landmark or coordinates.
            Check(view.Texts["goToBox"] == "Street, landmark or coordinates" && !view.Texts.ContainsKey("goToLatitude") && !view.Texts.ContainsKey("goToLongitude"),
                "go to: one box instead of the latitude and longitude fields");
            Check(view.Texts["clearGoTo"] == "Clear the go to box", "go to: the box's clear button");
            Check(view.GoToHelp == "A street or landmark in the generated area, or coordinates as latitude, longitude.", "go to: the help line: " + view.GoToHelp);
            Check(view.Go.Enabled && view.Go.Label == "Go", "go to: Go is enabled");
            PanelView searching = View(new PanelInput { End = ImportEnd.Finished, GoToSearching = true });
            Check(!searching.Go.Enabled, "go to: Go is disabled while the place search runs");
            Check(PanelTexts.GoToUnreadable("abc", new string('9', 45)) == "Go to could not read latitude \"abc\" and longitude \"" + new string('9', 40)
                + "...\" as decimal degrees (latitude -90 to 90, longitude -180 to 180). Clear the fields with x and type them again.", "go to: an unreadable field is quoted, long text cut");
            Check(PanelTexts.CameraAt(38.5, -121.75, 12.34, -5, 20, 45, 800, true, detailed: true) == "Camera at 38.500000, -121.750000: map x 12.3, z -5.0, ground 20.0 m; looking north, down at 45.0 degrees from 800.0 m (outside the playable area; the camera stops at its edge)",
                "go to: the camera line with the diagnostic tables on");
            // Spec review, scope creep: the map position, tilt and distance and the open road ends are for finding faults.
            Check(PanelTexts.CameraAt(38.5, -121.75, 12.34, -5, 20, 45, 800, false, detailed: false) == "Camera at 38.500000, -121.750000",
                "go to: the camera line names only the latitude and longitude with the diagnostic tables off");
            var withRoadEnd = AtDavis(new PanelInput { End = ImportEnd.Finished, GoToTargets = new[] { new GoToTarget("Map centre", 38.5449, -121.7405, 0, 0),
                new GoToTarget("Putah Creek", 38.52, -121.8, 10, 20), new GoToTarget("Open road end on B Street", 38.54, -121.74, 5, 5, diagnostic: true) } });
            Check(View(withRoadEnd).GoToTargets.Select(g => g.Name).SequenceEqual(new[] { "Map centre", "Putah Creek" }),
                "go to: no open road end among the quick targets with the diagnostic tables off");
            withRoadEnd.DiagnosticTables = true;
            Check(View(withRoadEnd).GoToTargets.Count == 3, "go to: the open road ends with the diagnostic tables on");
        }

        private static void TextsAndJson()
        {
            var input = AtDavis(new PanelInput
            {
                MapSizeMetres = 14336, End = ImportEnd.Finished, Report = SampleReport(), ReportPath = "C:\\reports\\a \"quoted\" name.txt", ReportFolder = "C:\\reports",
                GoToTargets = new[] { new GoToTarget("Map centre", 38.5449, -121.7405, 0, 0) }, RoadBuilderReason = string.Empty,
            });
            PanelView view = View(input);
            PanelView suggested = View(AtDavis(new PanelInput { MapSizeMetres = 14336, PlaceCheck = CheckOfDavis(Advice120()) }));
            var shown = new[] { view.ScaleLabel, view.WidthLine, view.ScaleNote, view.RoadBuilderNote, view.Progress, view.GoToHelp, view.ReportPathLine, view.Heading, view.CancelQuestion,
                    suggested.SuggestionLine, suggested.SuggestionTooltip, suggested.UseSuggestion.Label, PanelTexts.CheckingPlace, PanelTexts.CheckFailed(PanelTexts.NoRoadCatalogue),
                    PanelTexts.GoToNeedsMap, PanelTexts.RoadBuilderFailed, PanelTexts.Searching, PanelTexts.SearchUnavailable,
                    view.PlaceLine, view.VersionLine, view.Advanced.Label, view.Back.Label, PanelTexts.ImportBlocked, PanelTexts.ChoosePlaceFirst, PanelTexts.Stopping,
                    PanelTexts.ProblemReportLine(ProblemReportStep.Created, @"C:\r\p.zip"), PanelTexts.ProblemReportLine(ProblemReportStep.Creating, string.Empty),
                    PanelTexts.SearchEmpty, PanelTexts.SearchUnreadable, PanelTexts.SearchNothingFound("Nowhere"), PanelTexts.TypedCoordinates,
                    PanelTexts.CameraAt(1, 2, 3, 4, 5, 6, 7, true, false), PanelTexts.AppliedLayers((Layer[])Enum.GetValues(typeof(Layer)), Layer.CulDeSacs) }
                .Concat(view.Summary).Concat(view.NextSteps).Concat(PanelTexts.KnownLimits)
                .Concat(new[] { view.OpenReportFolder.Label, view.KnownLimitsFold.Label, PanelTexts.CancelQuestion, PanelTexts.ConfirmCancel, PanelTexts.KeepImporting })
                .Concat(Enum.GetValues(typeof(ImportEnd)).Cast<ImportEnd>().Select(PanelTexts.Heading))
                .Concat(Enum.GetValues(typeof(DetailLevel)).Cast<DetailLevel>().Select(PanelTexts.DetailLevelDescription))
                .Concat(view.Texts.Where(t => t.Key != "showCredits").Select(t => t.Value))
                .Concat(view.Layers.Concat(view.DetailLevels).Concat(view.TreeDensities).Concat(view.Smoothings).Select(c => c.Label))
                .Concat(Enum.GetValues(typeof(ImportRefusal)).Cast<ImportRefusal>().Select(r => PanelTexts.RefusalLine(r, string.Empty)))
                .Concat(Enum.GetValues(typeof(ImportEnd)).Cast<ImportEnd>().Select(e => PanelTexts.EndLine(e, string.Empty)));
            Check(shown.All(t => t.All(c => c < 128)), "texts: every panel text is ASCII, apart from the credits and the Road Builder check");
            // Spec review, wrong 3: the player reads generating, the place, the report; never Import (the glossary's word for the code).
            Check(!shown.Any(t => t.Contains("Import")), "texts: no shown text says Import: " + string.Join(" | ", shown.Where(t => t.Contains("Import"))));
            Check(view.Credits.Count == 10
                && view.Credits.Any(line => line.StartsWith("Roads, paths, rail, road names, mapped street trees and place search: \u00a9 OpenStreetMap contributors", StringComparison.Ordinal))
                && !view.Credits.Any(line => line.Contains("CHMv2"))
                && view.Credits.Any(line => line.StartsWith("US sea-floor preview: ", StringComparison.Ordinal))
                && view.Credits.Any(line => line.StartsWith("European sea-floor preview: ", StringComparison.Ordinal)),
                "texts: the data credits include OpenStreetMap and regional bathymetry, and no canopy height");

            string json = view.ToJson();
            using var document = System.Text.Json.JsonDocument.Parse(json);
            System.Text.Json.JsonElement root = document.RootElement;
            Check(!root.GetProperty("busy").GetBoolean() && root.GetProperty("layers").GetArrayLength() == PanelDefaults.AllLayers.Count(), "json: busy and the Layers");
            Check(root.GetProperty("summary").GetArrayLength() == view.Summary.Count && root.GetProperty("summary")[0].GetString() == view.Summary[0], "json: the summary lines");
            Check(root.GetProperty("heading").GetString() == "Finished" && root.GetProperty("nextSteps").GetArrayLength() == 3
                && root.GetProperty("openReportFolder").GetProperty("visible").GetBoolean() && root.GetProperty("knownLimitsFold").GetProperty("label").GetString() == "+ Beta: known limits"
                && root.GetProperty("knownLimitLines").GetArrayLength() == 0 && root.GetProperty("cancelQuestion").GetString() == string.Empty
                && root.GetProperty("confirmCancel").GetProperty("id").GetString() == "confirmCancel" && root.GetProperty("keepImporting").GetProperty("id").GetString() == "keepImporting",
                "json: the finished screen's parts and the cancel question");
            Check(root.GetProperty("reportPathLine").GetString() == view.ReportPathLine, "json: quotes and backslashes survive");
            Check(root.GetProperty("import").GetProperty("enabled").GetBoolean() && !root.GetProperty("cancel").GetProperty("visible").GetBoolean(), "json: a control's state");
            Check(root.GetProperty("texts").GetProperty("emptyMapLine").GetString() == view.Texts["emptyMapLine"], "json: the fixed labels");
            Check(root.GetProperty("state").GetString() == "finished" && root.GetProperty("sections").GetArrayLength() == 8
                && root.GetProperty("importBlock").GetString() == string.Empty && root.GetProperty("versionLine").GetString() == "Version unknown", "json: the state and its parts");
            Check(root.GetProperty("goToTargets")[0].GetProperty("latitude").GetString() == "38.544900", "json: the quick targets");
            Check(root.GetProperty("credits").EnumerateArray().Select(item => item.GetString()).SequenceEqual(view.Credits)
                && json.Contains("\u00a9 OpenStreetMap"), "json: all credits, their characters written as they are");
        }

        private static string[] StepNames(params Layer[] layers) => View(new PanelInput { Busy = true, Layers = layers }).Steps.Select(s => s.Name).ToArray();

        /// <summary>Ticket #85: the steps are a fixed ordered list derived from the Layers selected.</summary>
        private static void StepsFromTheLayersSelected()
        {
            string[] all = View(new PanelInput { Busy = true }).Steps.Select(s => s.Name).ToArray();
            Check(all.SequenceEqual(new[]
            {
                "Working out the plan", "Shaping the terrain", "Filling the sea, lakes and rivers", "Painting the ground", "Building roads",
                "Placing roundabouts", "Placing turning circles", "Laying rail and tram tracks", "Building paths", "Setting traffic lights and signs",
                "Checking the outside connections", "Adding bike lanes, street trees and medians", "Naming the streets", "Placing fences and hedges", "Planting trees",
                "Placing natural resources", "Setting the climate", "Checking the lakes and rivers hold water", "Checking the built roads",
            }), "steps: the default Layers give 19 steps in the order they run: " + string.Join(" / ", all));
            Check(StepNames(Layer.Fences).SequenceEqual(new[] { "Working out the plan", "Placing fences and hedges" }), "steps: fences can run alone");
            Check(StepNames(Layer.TransitStops, Layer.Fences).SequenceEqual(new[] { "Working out the plan", "Placing fences and hedges" }),
                "steps: a legacy Transit stops selection adds no Import step");
            Check(StepNames(Layer.Terrain).SequenceEqual(new[] { "Working out the plan", "Shaping the terrain" }), "steps: Terrain alone is two steps");
            Check(StepNames(Layer.RoadNames, Layer.Roads).SequenceEqual(new[] { "Working out the plan", "Building roads", "Naming the streets", "Checking the built roads" }),
                "steps: Roads bring the check of built roads, in Import order whatever the selection order");
            Check(StepNames(Layer.RoadNames, Layer.TrafficControl, Layer.CulDeSacs, Layer.Roundabouts, Layer.RoadUpgrades).SequenceEqual(new[] { "Working out the plan" }),
                "steps: the Layers that need Roads have no step without Roads");
            Check(StepNames(Layer.Trees, Layer.Water).SequenceEqual(new[] { "Working out the plan", "Filling the sea, lakes and rivers", "Planting trees", "Checking the lakes and rivers hold water" }),
                "steps: Water brings the water check, at the end");
            Check(View(new PanelInput { Busy = true }).Steps.Select(s => s.Id).Take(3).SequenceEqual(new[] { "Planning", "Terrain", "Water" }), "steps: each step has an id");
            Check(ImportPlan.ApplyOrder.Select(ImportSteps.Of).SequenceEqual(ImportSteps.For(PanelDefaults.AllLayers, recheckBuiltRoads: true).Where(s => s != ImportStep.Planning
                && s != ImportStep.WaterCheck && s != ImportStep.RoadCheck)), "steps: the Layer steps follow the order the Mod applies Layers in");
            Check(View(new PanelInput()).Steps.Count == 0 && View(new PanelInput { End = ImportEnd.Finished }).StepLine.Length == 0, "steps: none while no Import runs");
            Check(Enum.GetValues(typeof(ImportStep)).Cast<ImportStep>().All(s => PanelTexts.StepName(s).All(c => c < 128)), "steps: every step name is ASCII");
        }

        /// <summary>Ticket #85: step name in plain words, "step N of M", a bar and the time elapsed; the small bar uses the same view.</summary>
        private static void StepsWhileGenerating()
        {
            Layer[] layers = { Layer.Terrain, Layer.Roads };
            PanelView planning = View(new PanelInput { Busy = true, Layers = layers, Progress = "Terrain: downloading USGS 3DEP elevation (2 of 4)", Elapsed = TimeSpan.FromSeconds(75.9), DiagnosticTables = true });
            Check(planning.StepLine == "Step 1 of 4: Working out the plan", "generating: planning is the first step: " + planning.StepLine);
            Check(planning.Progress == "Terrain: downloading USGS 3DEP elevation (2 of 4)", "generating: the detailed text stays as a second line with the diagnostic tables on");
            var live = View(new PanelInput { Busy = true, Layers = layers, Progress = "Roads: receiving roads (8 MB)",
                Work = WorkUnits.FromRoadCount(86000, 1, 28672), Elapsed = TimeSpan.FromMinutes(6) });
            Check(live.Progress == "Roads: receiving roads (8 MB)" && live.TimeLeftLine.Contains("minutes left"),
                "generating: a large unchecked map shows activity and a rough time from its road count: " + live.TimeLeftLine);
            var detail = new PanelInput { Busy = true, Progress = "Roads: merged 117 divided road stretches " + new string('x', 200) };
            Check(View(detail).Progress == "Roads: merged 117 divided road stretches...", "generating: long planning details fit the panel");
            detail.DiagnosticTables = true;
            Check(View(detail).Progress == detail.Progress, "generating: diagnostics keep the whole planning line");
            Check(planning.BarPercent == 1 && live.BarPercent > planning.BarPercent && live.BarPercent < 25,
                "generating: planning advances within the first step as its road count becomes known");
            Check(WorkUnits.FromRoadCount(12000, 1.2, 12000).RoadPieces == 12000 && WorkUnits.FromRoadCount(12000, 1.2, 12000).Trees == 100000,
                "generating: the road count is already clipped, only tree area needs scaling");
            Check(planning.ElapsedLine == "Time elapsed: 01:15", "generating: the time elapsed: " + planning.ElapsedLine);

            PanelView roads = View(new PanelInput { Busy = true, Layers = layers, Step = ImportStep.Roads });
            Check(roads.StepLine == "Step 3 of 4: Building roads", "generating: the step name and step N of M: " + roads.StepLine);
            Check(roads.BarPercent == 50, "generating: the bar holds the steps done: " + roads.BarPercent);
            Check(roads.Steps.Select(s => s.Status).SequenceEqual(new[] { "done", "done", "current", "waiting" }), "generating: each step's status");
            Check(View(new PanelInput { Busy = true, Layers = layers, Step = ImportStep.Roads, StepShare = 0.5 }).BarPercent == 62,
                "generating: the bar moves within a step that knows how far it is");
            Check(View(new PanelInput { Busy = true, Layers = layers, Step = ImportStep.Roads, StepShare = 3 }).BarPercent == 75, "generating: a step's share is at most the whole step");
            PanelView check = View(new PanelInput { Busy = true, Layers = layers, Step = ImportStep.RoadCheck });
            Check(check.StepLine == "Step 4 of 4: Checking the built roads" && check.BarPercent == 75, "generating: the check of built roads is the last step");

            // A selected Layer that planned nothing has no work: its step passes at once and the count stays.
            PanelView skipped = View(new PanelInput { Busy = true, Layers = new[] { Layer.Water, Layer.Trees }, Step = ImportStep.Trees });
            Check(skipped.StepLine == "Step 3 of 4: Planting trees" && skipped.Steps[1].Status == "done", "generating: a step with nothing to do counts as done");

            Check(roads.MiniBar.Visible && !View(new PanelInput()).MiniBar.Visible, "small bar: shown while generating, not otherwise");
            Check(roads.MiniBar.Label == "Building roads, step 3 of 4", "small bar: the step and its number: " + roads.MiniBar.Label);

            string json = roads.ToJson();
            using var document = System.Text.Json.JsonDocument.Parse(json);
            System.Text.Json.JsonElement root = document.RootElement;
            Check(root.GetProperty("stepLine").GetString() == roads.StepLine && root.GetProperty("barPercent").GetInt32() == 50
                && root.GetProperty("elapsedLine").GetString() == "Time elapsed: 00:00", "json: the step line, the bar and the time elapsed");
            Check(root.GetProperty("steps").GetArrayLength() == 4 && root.GetProperty("steps")[2].GetProperty("status").GetString() == "current"
                && root.GetProperty("steps")[2].GetProperty("id").GetString() == "Roads", "json: the steps with id, name and status");
            Check(root.GetProperty("miniBar").GetProperty("visible").GetBoolean(), "json: the small bar");
        }

        /// <summary>Ticket #85: a failed download or Layer is named while the rest carries on.</summary>
        private static void FailedLayersAreNamed()
        {
            Layer[] layers = { Layer.Terrain, Layer.Roads, Layer.Trees };
            var input = new PanelInput
            {
                Busy = true, Layers = layers, Step = ImportStep.Trees,
                Problems = new[] { new LayerProblem(Layer.Roads, "the OpenStreetMap road servers did not answer.", whilePlanning: true) },
            };
            PanelView view = View(input);
            Check(view.Problems.SequenceEqual(new[] { "Roads could not be planned: the OpenStreetMap road servers did not answer. The rest carries on." }),
                "failed: a Layer that could not be planned is named: " + string.Join(" | ", view.Problems));
            Check(view.Steps.Single(s => s.Id == "Roads").Status == "failed" && view.Steps.Single(s => s.Id == "Trees").Status == "current", "failed: its step is marked and the next step runs");
            Check(view.StepLine == "Step 4 of 5: Planting trees", "failed: the count carries on");
            Check(PanelTexts.ProblemLine(new LayerProblem(Layer.Trees, "the game has no tree prefabs suited to a forest", whilePlanning: false))
                == "Trees could not be placed on the map: the game has no tree prefabs suited to a forest. The rest carries on.", "failed: a Layer that failed on the map");
            Check(View(new PanelInput { End = ImportEnd.Finished, Problems = input.Problems }).Problems.Count == 0, "failed: once the Import ended the report says it");

            Layer[] selected = { Layer.Water, Layer.Roads, Layer.RoadNames, Layer.Trees, Layer.Climate };
            var report = new ImportReport(new[]
            {
                new LayerReport(Layer.Water, new[] { new ReportEntry(Outcome.Built, "Sea", string.Empty) }),
                new LayerReport(Layer.Roads, new[] { new ReportEntry(Outcome.Skipped, "Roads", "the OpenStreetMap road servers did not answer") }),
                new LayerReport(Layer.RoadNames, new[] { new ReportEntry(Outcome.Skipped, "Road names", "no roads were planned") }),
                new LayerReport(Layer.Trees, new[] { new ReportEntry(Outcome.Skipped, "Parks and orchards", "the park download failed"), new ReportEntry(Outcome.Skipped, "Tree cover", "the WorldCover download failed") }),
                new LayerReport(Layer.Climate, new ReportEntry[0]),
            });
            var notPlanned = ImportSteps.NotPlanned(selected, l => l == Layer.Water, report);
            Check(notPlanned.Select(p => p.Layer).SequenceEqual(new[] { Layer.Roads, Layer.Trees }),
                "failed: after planning, the Layers selected that planned nothing for a reason are named, not those that only needed them: " + string.Join(",", notPlanned.Select(p => p.Layer)));
            Check(notPlanned[0].WhilePlanning && notPlanned[0].Reason == "the OpenStreetMap road servers did not answer" && notPlanned[1].Reason == "the park download failed",
                "failed: the first reason the report gives");

            Layer[] withRoundabouts = { Layer.Roads, Layer.Roundabouts };
            ImportReport Roundabouts(params ReportEntry[] entries) => new ImportReport(new[] { new LayerReport(Layer.Roads, new[] { new ReportEntry(Outcome.Built, "a road", string.Empty) }), new LayerReport(Layer.Roundabouts, entries) });
            Check(ImportSteps.NotPlanned(withRoundabouts, l => l == Layer.Roads, Roundabouts()).Count == 0, "failed: a Layer with nothing to apply is not named");
            Check(ImportSteps.NotPlanned(withRoundabouts, l => l == Layer.Roads, Roundabouts(new ReportEntry(Outcome.Skipped, "ring 1", "too wide"))).Count == 0,
                "failed: a Layer that left out its few features is not named");
            Check(ImportSteps.NotPlanned(withRoundabouts, l => l == Layer.Roads, Roundabouts(new ReportEntry(Outcome.Skipped, "Roundabouts", "could not be planned: boom"))).Single().Layer == Layer.Roundabouts,
                "failed: a Layer whose planning threw is named");
        }

        /// <summary>Ticket #93: the estimate near Generate once the place is checked, and the time left while generating.</summary>
        private static void TimeEstimateShown()
        {
            // The place check of the San Francisco recording at Everything: 2261.4 km of road in the 1:1 area.
            var check = new PlaceCheck(PlaceCheck.Key("37.7749", "-122.4194", DetailLevel.Everything, 14336), Advice120(), string.Empty, 2261400);
            var choosing = new PanelInput { Latitude = "37.7749", Longitude = "-122.4194", DetailLevel = DetailLevel.Everything, MapSizeMetres = 14336, PlaceCheck = check };
            Check(View(choosing).EstimateLine == "Estimated time: about 29 minutes", "estimate: shown once the place is checked (San Francisco took 33): " + View(choosing).EstimateLine);
            Check(View(new PanelInput { Latitude = "37.7749", Longitude = "-122.4194", DetailLevel = DetailLevel.Everything, MapSizeMetres = 14336, Checking = true }).EstimateLine.Length == 0,
                "estimate: none while the place is being checked");
            choosing.ScalePercent = 150;
            Check(View(choosing).EstimateLine == "Estimated time: about 13 minutes", "estimate: follows the Scale: " + View(choosing).EstimateLine);
            choosing.ScalePercent = 100;
            choosing.DetailLevel = DetailLevel.Streets;
            Check(View(choosing).EstimateLine.Length == 0, "estimate: another Road Detail waits for its own check");
            choosing.DetailLevel = DetailLevel.Everything;
            choosing.Layers = new[] { Layer.Terrain, Layer.Water };
            Check(View(choosing).EstimateLine == "Estimated time: about 4 minutes", "estimate: only the Layers selected: " + View(choosing).EstimateLine);
            Check(View(choosing).ToJson().Contains("\"estimateLine\":\"Estimated time: about 4 minutes\""), "json: the estimate");

            var planning = new PanelInput { Busy = true, PlaceCheck = check, Elapsed = TimeSpan.FromSeconds(40) };
            Check(View(planning).TimeLeftLine == "Time left: working out the plan" && View(planning).MiniBar.Label == "Working out the plan, step 1 of 19",
                "time left: no number while the plan is worked out");
            var times = new StepTimes();
            times.Observe(ImportStep.Planning, TimeSpan.Zero);
            times.Observe(ImportStep.Roads, TimeSpan.FromSeconds(244));
            var roads = new PanelInput { Busy = true, Step = ImportStep.Roads, Elapsed = TimeSpan.FromSeconds(244), Times = times, Work = new WorkUnits(31243, 18720, 830, 61406) };
            PanelView start = View(roads);
            Check(start.TimeLeftLine == "About 24 minutes left" && start.MiniBar.Label == "Building roads, step 5 of 19, about 24 minutes left",
                "time left: from the plan once it is made: " + start.TimeLeftLine + " / " + start.MiniBar.Label);
            roads.Elapsed = TimeSpan.FromSeconds(844);
            Check(View(roads).TimeLeftLine == "About 14 minutes left", "time left: falls as the step runs: " + View(roads).TimeLeftLine);
            Check(View(roads).ToJson().Contains("\"timeLeftLine\":\"About 14 minutes left\""), "json: the time left");
            Check(View(new PanelInput()).TimeLeftLine.Length == 0, "time left: none while no Import runs");
        }

        private const string DavisLatitude = "38.5449", DavisLongitude = "-121.7405";

        /// <summary>The input with Davis as its place; a new panel has no place (spec #82, story 29).</summary>
        private static PanelInput AtDavis(PanelInput input)
        {
            input.Latitude = DavisLatitude;
            input.Longitude = DavisLongitude;
            return input;
        }

        private static void Check(bool ok, string name)
        {
            _checks++;
            if (!ok) throw new InvalidOperationException("FAIL  " + name);
            Console.WriteLine("PASS  " + name);
        }
    }
}
