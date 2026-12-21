using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Panel
{
    /// <summary>
    /// Every text the panel shows the player, and the Mod's own messages (refusals, the line an
    /// Import ends with, scale suggestion, Go to and place search messages). Panel strings stay
    /// ASCII (the game font has no dash), except the credits' names and the Road Builder check.
    /// A running Import is named by its step (<see cref="StepName"/>); the detailed step texts (Core's
    /// planning progress, the Mod's apply steps and the bridge systems' progress) are passed through
    /// as they are, as a second line.
    /// </summary>
    public static class PanelTexts
    {
        public const string Title = "World Engine";
        /// <summary>The three stages shown across the top of the panel: choosing the place, generating, finished.</summary>
        public const string StagePlace = "Place";
        public const string StageGenerate = "Generate";
        public const string StageFinished = "Finished";
        /// <summary>The headings of the cards that had none: the place, what was built, the Import report.</summary>
        public const string PlaceGroup = "Place";
        public const string SummaryGroup = "What was built";
        public const string ReportGroup = "Report";
        public const string Close = "Close";
        public const string CloseButton = "X";
        /// <summary>The one line under Generate on the first screen.</summary>
        public const string EmptyMapLine = "Needs a new empty map. Generating cannot be undone.";
        public const string AdvancedFold = "Advanced";

        /// <summary>The Advanced fold's groups (ticket #84), by group id.</summary>
        public static string AdvancedGroup(string id) => id switch
        {
            "area" => "Area",
            "build" => "What to build",
            "look" => "Look",
            "roads" => "Roads",
            _ => "Developer",
        };

        /// <summary>The headings of the Layer checkboxes under What to build.</summary>
        public const string LandLayers = "Land";
        public const string WaterLayers = "Water";
        public const string RoadLayers = "Roads and paths";
        public const string RailLayers = "Rail";
        public const string NatureLayers = "Nature";
        public const string LatitudeLabel = "Latitude";
        public const string LongitudeLabel = "Longitude";
        public const string ScaleGroup = "Scale";
        public const string SmallerScale = "Smaller scale";
        public const string LargerScale = "Larger scale";
        public const string LayersGroup = "Layers";
        /// <summary>The player sees "Road Detail"; the code and the glossary say Detail level (spec #82).</summary>
        public const string DetailLevelGroup = "Road Detail";
        public const string TreeDensityGroup = "Tree density";
        public const string RoadClassesGroup = "Road classes";
        public const string RoadClassesTooltip = "Which of the roads in Road Detail are built. Highways: motorways, trunk roads and ramps. Arterials: primary and secondary roads. Collectors: tertiary roads. Local: streets and service roads. Choose All, or any combination, and build the rest yourself.";
        public const string RoadClassesAll = "All";
        public const string SmoothingGroup = "Terrain smoothing";
        public const string ForceInvalidShape = "Force roads the game calls an invalid shape";
        public const string RecheckBuiltRoads = "Check the built roads";
        public const string DiagnosticTables = "Write the diagnostic tables";
        public const string ParkingLots = "Parking lots (trial)";
        public const string MappedGroundPaint = "Mapped rock, scree and tidal flats";
        public const string LeftHandTraffic = "Left-hand traffic";
        public const string LeftHandTrafficTooltip = "You can override the driving side set from the map centre. Choose the same side in New Game to keep one-way streets pointing the right way.";
        public const string UnknownTrafficSideTooltip = "The country is unknown here, so your choice was kept. Turn on to drive on the left and match this choice in New Game.";
        public const string RealSeaFloor = "Real sea floor";
        /// <summary>Under Advanced, Roads; shown only while Road Builder is installed (ticket #88).</summary>
        public const string UseRoadBuilder = "Use Road Builder roads (more accurate; the map then needs Road Builder and World Engine to load)";
        /// <summary>The player sees "Generate"; the code and the glossary say Import (spec #82).</summary>
        public const string ImportButton = "Generate";
        public const string ImportBlocked = "Start a new empty map to generate here";
        public const string CancelButton = "Cancel";
        public const string CancelQuestion = "Stop generating? The map will be left partly built and cannot be continued.";
        public const string ConfirmCancel = "Stop";
        public const string KeepImporting = "Keep generating";
        public const string Back = "Back";
        public const string NextStepsGroup = "What to do next";
        public const string OpenReportFolder = "Open report folder";
        public const string KnownLimitsFold = "Beta: known limits";
        public const string ReportProblem = "Report a problem";
        public const string CreateProblemReport = "Create report";
        public const string CancelProblemReport = "Cancel";
        public const string ProblemReportIntro = "The zip will hold:";
        public const string ProblemReportPrivacy = "Your Windows user name is taken out of every path. Nothing is uploaded.";
        public const string GoToGroup = "Go to";
        /// <summary>The finished screen's one Go to box (ticket #96).</summary>
        public const string GoToBox = "Street, landmark or coordinates";
        public const string ClearGoTo = "Clear the go to box";
        public const string ClearButton = "x";
        public const string Go = "Go";
        public const string SearchPlaceholder = "Place name or coordinates";
        public const string Search = "Search";
        public const string ShowCredits = "Data: © OpenStreetMap contributors, OpenFreeMap, ESA WorldCover, USGS, Copernicus, NASA POWER, Beck et al. Show credits";
        public const string HideCredits = "Hide data credits";

        // Tooltips (ticket #84): one or two sentences per option, shown on hover.
        public const string SearchTooltip = "Type a place name or coordinates and pick a result. The map is built around that point.";
        public const string PlaceTooltip = "The centre of the map in decimal degrees. Picking a search result fills these in.";
        public const string ScaleTooltip = "How the real place is fitted to the map; 100% keeps real distances. Change it under Advanced, Area.";
        public const string ScaleStepperTooltip = "Above 100% the map shows less of the place, with fewer rough roads and flatter terrain. Below 100% it shows more, with more short streets lost.";
        public const string DetailLevelTooltip = "How much of the real road network is built. More detail takes longer and gives more short roads the game builds rough.";
        public const string ImportTooltip = "Builds the place on this map with the options chosen. It needs a new empty map and cannot be undone.";
        public const string TreeDensityTooltip = "How closely trees stand, and so how many are planted. Lower keeps the frame rate up.";
        public const string SmoothingTooltip = "Smooths noisy elevation data. Light suits most places; Strong is for ground that comes out jagged.";
        public const string RoadBuilderTooltip = "Builds some streets with Road Builder road types that match the real road better. A map with them needs Road Builder and World Engine to load.";
        public const string ForceInvalidShapeTooltip = "Builds roads the game calls an invalid shape anyway, so the network stays whole; they are counted as rough. Off leaves them out.";
        public const string RecheckBuiltRoadsTooltip = "After building, checks every built road piece under the rules of a city and reports how many the game would refuse to change. Off skips the check and saves time.";
        public const string DiagnosticTablesTooltip = "Writes large tables of the built roads, placement flags and road warnings to the reports folder. Only for finding faults.";
        public const string MappedGroundPaintTooltip = "Adds mapped rock, scree and tidal flats to Ground paint. Turn off to use the general land cover for these surfaces.";
        public const string RealSeaFloorTooltip = "Uses measured sea depths where available. Turn off to use an approximate sea floor.";
        public const string ParkingLotsTooltip = "Paves mapped surface car parks and lays out parking spaces that cars can use, with drive aisles where none are mapped. Still a trial: some aisles overlap their spaces.";
        public const string GoToTooltip = "Moves the camera to a street of the generated map, a landmark inside it (found by the place search), or a latitude and longitude.";
        public const string GoTooltip = "Moves the camera to the street, landmark or coordinates typed above.";

        /// <summary>What a Layer builds, in one or two sentences (from the <see cref="Layer"/> definitions).</summary>
        public static string LayerTooltip(Layer layer) => layer switch
        {
            Layer.Terrain => "Real ground heights for the map and the land around it.",
            Layer.Water => "The sea, lakes, rivers and canals, filled with the game's water.",
            Layer.Roads => "The real road network with its bridges and some tunnels. Most other road Layers need it.",
            Layer.RoadNames => "Real street names on the built roads. Needs Roads.",
            Layer.TrafficControl => "Traffic lights, all-way stops and stop or give-way signs where they are mapped. Needs Roads.",
            Layer.CulDeSacs => "The game's turning circles on mapped turning circles and loops. Needs Roads.",
            Layer.Trees => "Trees in the real tree cover, parks and orchards.",
            Layer.Ground => "Ground paint: fields, sand, bare rock, dry grass and forest floor.",
            Layer.Roundabouts => "The game's roundabouts on small roundabouts; larger rings stay one-way roads. Needs Roads.",
            Layer.Rail => "Surface railway and tram tracks.",
            Layer.TransitStops => "Mapped stops on imported roads and tram tracks. Draw your own lines after the Import.",
            Layer.NaturalResources => "Fertile land, forest, ore, oil and groundwater, approximated from real data.",
            Layer.Fences => "Mapped fences and hedges outside built-up blocks.",
            Layer.Paths => "Footpaths, cycle paths, pedestrian streets and steps, joined to the roads.",
            Layer.OutsideConnections => "The game's outside connections where a main road or railway leaves the map.",
            Layer.RoadUpgrades => "Bike lanes, wide sidewalks, street trees, medians and lighting where they are mapped. Needs Roads.",
            _ => "The map's coordinates and the regional climate of the place.",
        };

        /// <summary>One line per data source Core downloads today, worded as each source's licence asks.</summary>
        public static readonly IReadOnlyList<string> Credits = new[]
        {
            "Climate normals: NASA Langley Research Center POWER (power.larc.nasa.gov).",
            "Roads, paths, rail, road names, mapped street trees and place search: © OpenStreetMap contributors, ODbL (openstreetmap.org/copyright). Downloaded from public Overpass API servers; search by Nominatim.",
            "Water, land use, parks and orchards, building footprints, and roads when the OpenStreetMap road servers are unavailable: OpenFreeMap, © OpenMapTiles, data © OpenStreetMap contributors (ODbL).",
            "Tree cover, ground paint and fertile land: © ESA WorldCover project 2021 / Contains modified Copernicus Sentinel data (2021) processed by ESA WorldCover consortium. CC BY 4.0.",
            "Climate zones: Köppen-Geiger map 1991-2020 (0.1 degree) from Beck, H. E. et al., High-resolution (1 km) Köppen-Geiger maps for 1901-2099 based on constrained CMIP6 projections, Scientific Data 10, 724 (2023). CC BY 4.0; converted to run-length rows.",
            "Elevation in the United States: USGS 3D Elevation Program (3DEP), public domain.",
            "US sea-floor preview: " + Providers.Bathymetry.RegionalBathymetry.NoaaCredit + ", public domain.",
            "European sea-floor preview: " + Providers.Bathymetry.RegionalBathymetry.EmodnetCredit
                + ". EMODnet created the EU-owned DTM (emodnet.ec.europa.eu), CC BY 4.0, doi:10.12770/cf51df64-56f9-4a99-b1aa-36b8d7b743a1. Adapted to the map's ocean mask and height range.",
            "Ore and oil deposits in the United States: U.S. Geological Survey, Mineral Resources Data System (MRDS), public domain.",
            "Elevation elsewhere and around the map: Copernicus DEM GLO-30 and GLO-90, produced using Copernicus WorldDEM-30 and WorldDEM-90 © DLR e.V. 2010-2014 and © Airbus Defence and Space GmbH 2014-2018 provided under COPERNICUS by the European Union and ESA; all rights reserved.",
        };

        /// <summary>A fold's label: "+" while closed, "-" while open, then its text.</summary>
        public static string Fold(bool open, string text) => (open ? "- " : "+ ") + text;

        /// <summary>The place Generate uses: the picked name with its coordinates, or the coordinates typed.</summary>
        public static string PlaceLine(string name, string latitude, string longitude)
        {
            string at = latitude.Trim() + ", " + longitude.Trim();
            return "Place: " + (string.IsNullOrWhiteSpace(name) ? at : name.Trim() + " (" + at + ")");
        }

        /// <summary>Under Generate while no place is chosen; Generate is disabled.</summary>
        public const string ChoosePlaceFirst = "Choose a place first: search for it or type its coordinates.";

        /// <summary>The mod's version as the panel shows it.</summary>
        public static string VersionLine(string version) => "Version " + (string.IsNullOrWhiteSpace(version) ? "unknown" : version.Trim());

        /// <summary>One line under the chosen Road Detail (from the <see cref="DetailLevel"/> definitions).</summary>
        public static string DetailLevelDescription(DetailLevel level) => level switch
        {
            DetailLevel.MainRoads => "Motorways and main roads only; the fastest.",
            DetailLevel.Streets => "Main roads and streets, without driveways and parking aisles.",
            _ => "Every road, with driveways, parking aisles and tracks; the slowest.",
        };

        /// <summary>A checkbox label: its mark, then its text.</summary>
        public static string Checkbox(bool isChecked, string text) => (isChecked ? "[x] " : "[ ] ") + text;

        /// <summary>A Layer's name as the player reads it, in sentence case: the What to build checkboxes, the summary and every other line naming a Layer.</summary>
        public static string LayerLabel(Layer layer) => layer switch
        {
            Layer.Terrain => "Terrain",
            Layer.Water => "Water",
            Layer.Roads => "Roads",
            Layer.RoadNames => "Road names",
            Layer.TrafficControl => "Traffic lights and signs",
            Layer.CulDeSacs => "Turning circles",
            Layer.Trees => "Trees",
            Layer.Ground => "Ground paint",
            Layer.Roundabouts => "Roundabouts",
            Layer.Rail => "Rail",
            Layer.TransitStops => "Transit stops",
            Layer.NaturalResources => "Natural resources",
            Layer.Paths => "Paths",
            Layer.Fences => "Fences and hedges",
            Layer.OutsideConnections => "Outside connections",
            Layer.RoadUpgrades => "Road upgrades",
            _ => "Climate",
        };

        public static string DetailLevelLabel(DetailLevel level) => level switch
        {
            DetailLevel.MainRoads => "Main roads",
            DetailLevel.Streets => "Streets",
            _ => "Everything",
        };

        /// <summary>The Scale as the panel shows it: "1:1 (100%)" or "120%".</summary>
        public static string ScaleLabel(int scalePercent) =>
            scalePercent == 100 ? "1:1 (100%)" : scalePercent.ToString(CultureInfo.InvariantCulture) + "%";

        /// <summary>The real-world width the map covers at the Scale.</summary>
        public static string WidthLine(double mapSizeMetres, int scalePercent) => "Real-world width: " + (mapSizeMetres > 0
            ? (mapSizeMetres / (scalePercent / 100d) / 1000d).ToString("0.0", CultureInfo.InvariantCulture) + " km"
            : "unknown until a map is open");

        /// <summary>
        /// What a Scale other than 100% does, as measured (San Francisco, Everything, 2026-11-26: 3.9%
        /// of roads forced at 100%, 1.6% at 150%); heights are not scaled. Empty at 100%.
        /// </summary>
        public static string ScaleNote(int scalePercent) => scalePercent == 100 ? string.Empty : scalePercent > 100
            ? "Above 100%: fewer rough roads, less of the place, flatter terrain."
            : "Below 100%: more of the place, more short streets lost, steeper slopes.";

        /// <summary>The line while the automatic place check (ticket #92) runs.</summary>
        public const string CheckingPlace = "Checking this place...";
        public const string UnknownError = "unknown error";

        /// <summary>The line when the place check found nothing, and why.</summary>
        public static string CheckFailed(string why) => "This place could not be checked: " + why + ".";

        public const string NoRoadCatalogue = "the game's road catalogue could not be read";

        public const string GoToHelp = "A street or landmark in the generated area, or coordinates as latitude, longitude.";

        public const string GoToEmpty = "Type a street, a landmark or coordinates (latitude, longitude).";

        /// <summary>While the place search looks for a name that is no imported street.</summary>
        public static string GoToSearching(string query) => "Searching the generated area for \"" + Quote(query) + "\"...";

        /// <summary>No street and no place in the generated area has the name; the camera stays.</summary>
        public static string GoToNotFound(string query) => "No street or place named \"" + Quote(query) + "\" in the generated area; the camera did not move.";

        /// <summary>No street has the name and the place search could not be asked; the camera stays.</summary>
        public static string GoToSearchDown(string query) =>
            "No street named \"" + Quote(query) + "\" in the generated area, and the place search is unavailable right now; the camera did not move.";

        /// <summary>Several streets match what was typed: the one chosen.</summary>
        public static string GoToStreetChosen(int count, string query, string street) =>
            count.ToString(CultureInfo.InvariantCulture) + " streets match \"" + Quote(query) + "\": " + street + ", the one nearest the map centre";

        /// <summary>The Go to status: what was found (a street or place), then where the camera went.</summary>
        public static string GoneTo(string found, string cameraAt) => found.Length == 0 ? cameraAt : found + ". " + cameraAt;

        /// <summary>The button that sets the Scale to the suggestion.</summary>
        public const string UseSuggestion = "Use";

        /// <summary>The suggested Scale as the simple screen shows it.</summary>
        public static string Suggested(int scalePercent) => "Suggested: " + scalePercent.ToString(CultureInfo.InvariantCulture) + "%";

        /// <summary>
        /// Why a Scale is suggested, in plain words: the share of street pieces too short for the game
        /// at 100% and at the suggestion, and what a larger Scale costs (less of the place, flatter
        /// terrain, as heights are not scaled).
        /// </summary>
        public static string SuggestionTooltip(ScaleAdvice advice)
        {
            string percent = Share(advice.Scale);
            string atOne = "At 100% about " + Share(advice.ShortShare(1d)) + " of the street pieces between junctions are too short for the game";
            string measured = advice.MeasuredWith.Length == 0 ? string.Empty : " Measured with " + advice.MeasuredWith + ".";
            if (advice.Scale == 1d) return atOne + ", few enough. A larger Scale would show less of the place and flatter terrain." + measured;
            string cost = " A larger Scale shows less of the place (" + Share(ScaleAdvice.AreaShare(advice.Scale)) + " of the area at " + percent + ") and flatter terrain.";
            return atOne + (advice.DenseGrid
                ? "; even at " + percent + " about " + Share(advice.ShortShare(advice.Scale)) + " are (a dense street grid)."
                : "; at " + percent + " about " + Share(advice.ShortShare(advice.Scale)) + ".") + cost + measured;
        }

        private static string Share(double share) => (share * 100d).ToString("0", CultureInfo.InvariantCulture) + "%";

        /// <summary>Go to could not read the fields; quotes what arrived, so a field holding stale or run-together text is visible.</summary>
        public static string GoToUnreadable(string latitude, string longitude) =>
            "Go to could not read latitude \"" + Quote(latitude) + "\" and longitude \"" + Quote(longitude)
            + "\" as decimal degrees (latitude -90 to 90, longitude -180 to 180). Clear the fields with x and type them again.";

        public const string GoToNeedsMap = "Go to needs an open map and a place.";

        public static string GoToFailed(string message) => "Could not move the camera: " + message;

        /// <summary>
        /// Where Go to put the camera: the latitude and longitude, and the map position, tilt and
        /// distance only when <paramref name="detailed"/> (the Developer switch "Write the diagnostic tables").
        /// </summary>
        public static string CameraAt(double latitude, double longitude, double x, double z, double ground, double tilt, double distance, bool outside, bool detailed) =>
            "Camera at " + Degrees(latitude) + ", " + Degrees(longitude)
            + (detailed ? ": map x " + Tenths(x) + ", z " + Tenths(z) + ", ground " + Tenths(ground)
                + " m; looking north, down at " + Tenths(tilt) + " degrees from " + Tenths(distance) + " m" : string.Empty)
            + (outside ? " (outside the playable area; the camera stops at its edge)" : string.Empty);

        public const string CheckingRoadBuilder = "Checking for Road Builder…";
        public const string RoadBuilderFailed = "Road Builder registration or measurement failed. See the World Engine log.";

        public static string RoadBuilderUnavailable(string why) => "Road Builder is unavailable: " + why;

        // Why Road Builder cannot be used, shown under its option (ticket #88).
        public const string RoadBuilderNotActive = "Road Builder is not active.";
        public const string RoadBuilderNotInThisWorld = "Road Builder is unavailable in this editor world.";

        public static string RoadBuilderUnsupported(string version) => "Road Builder " + version + " is unsupported (requires 0.8.x).";

        /// <summary>The step text while the chosen Road Builder types are registered and measured, before planning.</summary>
        public const string PreparingRoadBuilder = "Preparing the Road Builder roads";

        /// <summary>The Roads note of an Import that used Road Builder types: how many pieces of each type were built.</summary>
        public static string RoadBuilderPiecesBuilt(IEnumerable<(string Type, int Pieces)> counts)
        {
            var list = counts.ToArray();
            return "Road Builder road pieces built: " + list.Sum(c => c.Pieces).ToString(CultureInfo.InvariantCulture)
                + (list.Length == 0 ? "." : " (" + string.Join(", ", list.Select(c => c.Type + ": " + c.Pieces.ToString(CultureInfo.InvariantCulture))) + ").");
        }

        /// <summary>The Roads note when Road Builder pieces were built.</summary>
        public const string RoadBuilderNeededToLoad = "This map needs Road Builder and World Engine to load these roads.";

        public const string RoadBuilderCountFailed = "The Road Builder road count failed. This map may need Road Builder and World Engine to load.";

        /// <summary>The Roads note when Road Builder roads were chosen and usable, but no type of them could be prepared.</summary>
        public const string RoadBuilderNotUsed = "Road Builder roads were chosen but none could be prepared; the game's own roads were used.";

        public const string Searching = "Searching...";
        public const string SearchUnavailable = "Search is unavailable right now; enter coordinates instead.";
        public const string SearchEmpty = "Type a place name or coordinates to search for.";
        public const string SearchUnreadable = "Could not read the search results; enter coordinates instead.";

        /// <summary>The place search found nothing for what was typed.</summary>
        public static string SearchNothingFound(string query) => "No place found for \"" + Quote(query) + "\".";

        /// <summary>The search result's name when coordinates were typed.</summary>
        public const string TypedCoordinates = "Typed coordinates";

        /// <summary>Why an Import did not start.</summary>
        public static string RefusalLine(ImportRefusal refusal, string detail) => refusal switch
        {
            ImportRefusal.None => string.Empty,
            ImportRefusal.BadCoordinates => "Enter latitude (-90 to 90) and longitude (-180 to 180) in decimal degrees, for example 38.5449 and -121.7405.",
            ImportRefusal.ScaleNotANumber => "The scale is not a number.",
            ImportRefusal.NoMapSize => NoMapSize,
            ImportRefusal.NoLayer => "Choose at least one thing to build.",
            ImportRefusal.MapNotEmpty => "This map already has roads or trees. " + ImportBlocked + ".",
            _ => detail,
        };

        public const string NoMapSize = "The map size could not be read from the game. Open a map in the Map Editor first.";

        /// <summary>
        /// The finished screen's line under its heading, in the player's words; none when it finished,
        /// as the heading says so. A stopped map is partly built: it is not to be saved but replaced.
        /// </summary>
        public static string EndLine(ImportEnd end, string detail) => end switch
        {
            ImportEnd.None or ImportEnd.Finished => string.Empty,
            ImportEnd.CancelledBeforePlanning or ImportEnd.CancelledWhilePlanning => "Stopped before anything was built. Nothing changed on the map.",
            ImportEnd.PlanningFailed => "The plan could not be worked out: " + detail,
            ImportEnd.Cancelled => "Built before stopping: " + detail + ". " + PartlyBuilt,
            ImportEnd.AbandonedMapUnloaded => "Stopped: the map was unloaded before generating finished.",
            _ => "Stopped: the game shut World Engine down.",
        };

        /// <summary>The Stopped screen's line about the partly built map.</summary>
        public const string PartlyBuilt = "The map is partly built; start a new empty map to try again.";

        /// <summary>The line while a Cancel winds the running Import down to its next safe point.</summary>
        public const string Stopping = "Stopping at the next safe point...";

        /// <summary>The ending as the saved report's header, the log and the problem report name it.</summary>
        public static string ReportEndLine(ImportEnd end, string detail) => end switch
        {
            ImportEnd.None => string.Empty,
            ImportEnd.Finished => "Import finished",
            ImportEnd.CancelledBeforePlanning => "Import cancelled before planning. Nothing was applied to the map.",
            ImportEnd.CancelledWhilePlanning => "Import cancelled while downloading and planning. Nothing was applied to the map.",
            ImportEnd.PlanningFailed => "Import failed while planning: " + detail,
            ImportEnd.Cancelled => "Import cancelled. Already applied to the map: " + detail + ". There is no undo; do not save the map if you do not want it.",
            ImportEnd.AbandonedMapUnloaded => "Import abandoned: the map was unloaded before it finished.",
            _ => "Import abandoned: the game shut World Engine down.",
        };

        /// <summary>The finished screen's mark: Finished, Stopped (any Cancel), Failed or Abandoned; empty before an Import ends.</summary>
        public static string Heading(ImportEnd end) => end switch
        {
            ImportEnd.None => string.Empty,
            ImportEnd.Finished => "Finished",
            ImportEnd.CancelledBeforePlanning or ImportEnd.CancelledWhilePlanning or ImportEnd.Cancelled => "Stopped",
            ImportEnd.PlanningFailed => "Failed",
            _ => "Abandoned",
        };

        /// <summary>What to do with a map once it finished.</summary>
        public static readonly IReadOnlyList<string> NextSteps = new[]
        {
            "1. Name the map.",
            "2. Save it.",
            "3. Find it under New Game, Custom Maps.",
        };

        public static readonly IReadOnlyList<string> LeftHandNextSteps =
            NextSteps.Append("4. Turn on left-hand traffic in New Game to keep one-way streets pointing the right way.").ToArray();

        /// <summary>The fixed limits of the beta (spec #82).</summary>
        public static readonly IReadOnlyList<string> KnownLimits = new[]
        {
            "Generating cannot be undone.",
            "Some roads need the Anarchy mod to edit in a city.",
            "Steep cities with stacked interchanges come out rough.",
            "Tunnels are partial.",
            "Rail is weak in dense cities.",
        };

        /// <summary>The Layers a cancelled Import already applied, the one it stopped in marked "(partly)".</summary>
        public static string AppliedLayers(IEnumerable<Layer> applied, Layer? partly)
        {
            string[] names = applied.Select(l => l == partly ? LayerLabel(l) + " (partly)" : LayerLabel(l)).ToArray();
            return names.Length == 0 ? "nothing" : string.Join(", ", names);
        }

        /// <summary>The tooltip of the line about roads that need the Anarchy mod.</summary>
        public const string RoadsNeedingAnarchyTooltip = "The game rejects edits to roads it considers too close together or misshapen. "
            + "In a city you cannot join a road or pipe to these roads, or to the roads meeting them, without rebuilding them or using the Anarchy mod.";

        /// <summary>
        /// The finished screen's line from the check of built roads (ticket #94): road pieces the game
        /// would refuse to change, of those checked, with the share. Says so when the check stopped
        /// early; empty when it did not run or no road was built.
        /// </summary>
        public static string RoadsNeedingAnarchy(RoadCheckResult? check)
        {
            if (check == null || check.Total <= 0) return string.Empty;
            const string line = "Roads you can't change in a city without the Anarchy mod: ";
            if (check.Checked <= 0)
                return line + "not known; stopped before any of " + Count(check.Total) + " road pieces was checked";
            int percent = (int)Math.Round(Math.Min(100d, check.RefusedRoads * 100d / check.Checked), MidpointRounding.AwayFromZero);
            string share = check.RefusedRoads > 0 && percent == 0 ? "<1%" : Count(percent) + "%";
            return line + Count(check.RefusedRoads) + " of " + Count(check.Checked) + " (" + share + ")"
                + (check.StoppedEarly ? "; stopped early after " + Count(check.Checked) + " of " + Count(check.Total) + " road pieces" : string.Empty);
        }

        /// <summary>The detailed step line while the built roads are checked.</summary>
        public static string RoadCheckProgress(int checkedPieces, int totalPieces, int refusedRoads) =>
            "Checking built roads: " + Count(checkedPieces) + " of " + Count(totalPieces) + ", " + Count(refusedRoads) + " the game would refuse now";

        // The Mod's detailed step texts while it applies the plan (shown with the diagnostic tables on).
        public const string StartingProgress = "Starting";
        public const string WritingHeightsProgress = "Terrain: writing heights to the map";
        public const string FillingWaterProgress = "Water: filling the sea, lakes and rivers";
        public const string WaterRecheckProgress = "Water: placing the lakes and rivers again and checking they hold water";
        public const string WaterRecheckPausedProgress = "Water: waiting for the game to run. Unpause the game to check the lakes and rivers";
        public const string WaterCheckSkippedNote = "The game was paused at the end, so the lakes and rivers were placed but not checked. Unpause the game and look at them before you save.";
        public const string ReadingGroundBackProgress = "Ground: reading the paint back from the game";
        public const string WritingResourcesProgress = "Natural resources: writing the resource cells";
        public const string ResourcesTakenUpProgress = "Natural resources: letting the game take them up";
        public const string BorderNodesProgress = "Outside connections: checking the border nodes";
        public const string NamingStreetsProgress = "Road names: naming the streets";
        public const string ClimateProgress = "Climate: applying the regional climate";

        public static string GroundStripProgress(int queued, int strips) =>
            "Ground: writing the paint, strip " + Count(queued) + " of " + Count(strips);

        /// <summary>Rail goes through the road hand-over; its text follows the Layer's name.</summary>
        public static string RailProgress(string handOver) => "Rail: " + handOver;

        public static string PlantingTreesProgress(int planted, int total) =>
            "Trees: planting " + planted.ToString("N0", CultureInfo.InvariantCulture) + " of " + total.ToString("N0", CultureInfo.InvariantCulture);

        /// <summary>The line under the summary naming the saved report's file; Open report folder shows where it is.</summary>
        public static string ReportSaved(string fileName) => "Report saved as " + fileName;

        /// <summary>Report a problem's list before the zip is made: one line per file, then what is left out and that nothing is sent.</summary>
        public static IReadOnlyList<string> ProblemReportContents(ProblemReport report) =>
            new[] { ProblemReportIntro }.Concat(report.Entries.Select(e => e.Name + ": " + e.Description)).Concat(new[] { ProblemReportPrivacy }).ToArray();

        /// <summary>While the problem report's files are read and its zip written, off the game's thread.</summary>
        public const string CreatingProblemReport = "Creating the report...";

        /// <summary>The file name of a path, whichever slashes it uses; the whole text when it is no path.</summary>
        public static string FileName(string path)
        {
            string text = (path ?? string.Empty).Trim();
            int slash = Math.Max(text.LastIndexOf('\\'), text.LastIndexOf('/'));
            return slash >= 0 && slash < text.Length - 1 ? text.Substring(slash + 1) : text;
        }

        /// <summary>The line once Report a problem made its zip (the detail is its path; only the file name is shown, its folder opened), or why it could not.</summary>
        public static string ProblemReportLine(ProblemReportStep step, string detail) => step switch
        {
            ProblemReportStep.Preparing or ProblemReportStep.Creating => CreatingProblemReport,
            ProblemReportStep.Created => "Report zip saved as " + FileName(detail) + " in the folder that opened. Describe the problem in the GitHub issue that opened and attach the zip.",
            ProblemReportStep.Failed => "The report zip could not be created: " + detail,
            _ => string.Empty,
        };

        /// <summary>The finished screen's summary has at most this many lines.</summary>
        public const int SummaryLineCount = 8;

        /// <summary>
        /// The finished screen's summary of an Import report (ticket #86), in the player's words:
        /// per Layer what was built (Built and Approximated), rough (Forced) and missing (the Skipped
        /// entries that were wanted and not built, <see cref="ReportMissing"/>; what was left out by
        /// design stays in the report only). A Layer whose entries count no features says no missing
        /// number. Layers wholly built, not built at all, or with nothing in the area share one line
        /// each; a Layer with rough or missing parts has its own line, until the lines run out and the
        /// rest are named on one line. The Import report itself keeps its own words.
        /// </summary>
        public static IReadOnlyList<string> SummaryLines(ImportReport report, int maxLines = SummaryLineCount)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            var full = new List<string>();
            var partial = new List<LayerReport>();
            var notBuilt = new List<string>();
            var none = new List<string>();
            foreach (LayerReport layer in report.Layers.OrderBy(l => l.Layer))
            {
                int built = layer.Built + layer.Approximated;
                if (layer.Entries.Count == 0) none.Add(LayerLabel(layer.Layer));
                else if (built == 0 && layer.Forced == 0) notBuilt.Add(LayerLabel(layer.Layer));
                else if (layer.Forced == 0 && !ReportMissing.Any(layer)) full.Add(LayerLabel(layer.Layer));
                else partial.Add(layer);
            }
            int room = Math.Max(1, maxLines - new[] { full, notBuilt, none }.Count(g => g.Count > 0));
            int ownLines = partial.Count <= room ? partial.Count : room - 1;
            var lines = new List<string>();
            if (full.Count > 0) lines.Add("Built in full: " + string.Join(", ", full));
            foreach (LayerReport layer in partial.Take(ownLines))
            {
                int missing = ReportMissing.Counts(layer.Layer) ? ReportMissing.Count(layer) : 0;
                lines.Add(LayerLabel(layer.Layer) + ": " + Count(layer.Built + layer.Approximated) + " built, "
                    + Count(layer.Forced) + " rough" + (missing > 0 ? ", " + Count(missing) + " missing" : string.Empty));
            }
            if (ownLines < partial.Count)
                lines.Add("Also rough or missing: " + string.Join(", ", partial.Skip(ownLines).Select(l => LayerLabel(l.Layer))) + " (see the report)");
            if (notBuilt.Count > 0) lines.Add("Not built: " + string.Join(", ", notBuilt));
            if (none.Count > 0) lines.Add("None in this area: " + string.Join(", ", none));
            return lines;
        }

        private static string Count(int n) => n.ToString(CultureInfo.InvariantCulture);

        /// <summary>Elapsed time as mm:ss.</summary>
        public static string Clock(TimeSpan elapsed)
        {
            long seconds = Math.Max(0, (long)Math.Floor(elapsed.TotalSeconds));
            return (seconds / 60).ToString("00", CultureInfo.InvariantCulture) + ":" + (seconds % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        /// <summary>A step of the running Import in plain words (ticket #85).</summary>
        public static string StepName(ImportStep step) => step switch
        {
            ImportStep.Planning => "Working out the plan",
            ImportStep.Terrain => "Shaping the terrain",
            ImportStep.Water => "Filling the sea, lakes and rivers",
            ImportStep.Ground => "Painting the ground",
            ImportStep.Roads => "Building roads",
            ImportStep.Roundabouts => "Placing roundabouts",
            ImportStep.CulDeSacs => "Placing turning circles",
            ImportStep.Rail => "Laying rail and tram tracks",
            ImportStep.Paths => "Building paths",
            ImportStep.TrafficControl => "Setting traffic lights and signs",
            ImportStep.OutsideConnections => "Checking the outside connections",
            ImportStep.RoadUpgrades => "Adding bike lanes, street trees and medians",
            ImportStep.RoadNames => "Naming the streets",
            ImportStep.TransitStops => "Placing mapped transit stops",
            ImportStep.Fences => "Placing fences and hedges",
            ImportStep.Trees => "Planting trees",
            ImportStep.NaturalResources => "Placing natural resources",
            ImportStep.Climate => "Setting the climate",
            ImportStep.Parking => "Building parking lots",
            ImportStep.WaterCheck => "Checking the lakes and rivers hold water",
            _ => "Checking the built roads",
        };

        /// <summary>"Step N of M: name".</summary>
        public static string StepLine(int number, int count, ImportStep step) =>
            "Step " + number.ToString(CultureInfo.InvariantCulture) + " of " + count.ToString(CultureInfo.InvariantCulture) + ": " + StepName(step);

        /// <summary>The small bar's label while the panel is closed: "name, step N of M".</summary>
        public static string MiniBarLine(int number, int count, ImportStep step) =>
            StepName(step) + ", step " + number.ToString(CultureInfo.InvariantCulture) + " of " + count.ToString(CultureInfo.InvariantCulture);

        /// <summary>The small bar's label with the time left once there is a number: "name, step N of M, about 14 minutes left".</summary>
        public static string MiniBarLine(int number, int count, ImportStep step, double? secondsLeft) =>
            MiniBarLine(number, count, step) + (secondsLeft == null ? string.Empty : ", " + About(secondsLeft.Value) + " left");

        public static string ParkingProgress(int finished, int total) =>
            StepName(ImportStep.Parking) + ": " + finished.ToString("N0", CultureInfo.InvariantCulture)
            + " of " + total.ToString("N0", CultureInfo.InvariantCulture);

        public static string ElapsedLine(TimeSpan elapsed) => "Time elapsed: " + Clock(elapsed);

        /// <summary>
        /// A time worded as an estimate (ticket #93), in whole minutes: "about 25 minutes", "about 1
        /// minute", or under a minute "less than a minute".
        /// </summary>
        public static string About(double seconds)
        {
            if (double.IsNaN(seconds) || seconds < 60d) return "less than a minute";
            long minutes = Math.Max(1L, (long)Math.Round(seconds / 60d, MidpointRounding.AwayFromZero));
            return "about " + minutes.ToString(CultureInfo.InvariantCulture) + (minutes == 1 ? " minute" : " minutes");
        }

        /// <summary>The estimate shown near Generate once the place check has finished.</summary>
        public static string EstimateLine(double seconds) => "Estimated time: " + About(seconds);

        /// <summary>No number while the plan is still being worked out.</summary>
        public const string TimeLeftUnknown = "Time left: working out the plan";

        /// <summary>The time left of the running Import: "About 14 minutes left", "Less than a minute left", or no number yet.</summary>
        public static string TimeLeftLine(double? seconds) => seconds == null ? TimeLeftUnknown : Capitalised(About(seconds.Value)) + " left";

        private static string Capitalised(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text.Substring(1);

        /// <summary>A Layer that could not be planned or failed on the map, named while the rest of the Import carries on.</summary>
        public static string ProblemLine(LayerProblem problem) =>
            LayerLabel(problem.Layer) + (problem.Partial ? " were skipped in part of the map: "
                : problem.WhilePlanning ? " could not be planned: " : " could not be placed on the map: ")
            + problem.Reason.Trim().TrimEnd('.') + ". The rest carries on.";

        /// <summary>A latitude or longitude as the Go to targets and the camera line show it.</summary>
        public static string Degrees(double value) => value.ToString("0.000000", CultureInfo.InvariantCulture);

        private static string Tenths(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);

        private static string Quote(string text) => text.Length > 40 ? text.Substring(0, 40) + "..." : text;
    }
}
