using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// Switches for trying a change on one machine without a new build: a text file
    /// "experiments.txt" in the mod's data folder with one "name=value" a line, read when an Import
    /// starts. No file, no line or an unreadable value means the normal behaviour. Not an option for
    /// players: the panel does not show it and the documents do not mention it.
    /// <para>vsync=keep leaves the game's frame pacing alone during an Import (see
    /// <see cref="ImportSystem.StartFramePacing"/>). batch=N hands roads, paths and tracks to the game
    /// N pieces a batch instead of Core's size (16 to 512).</para>
    /// </summary>
    public static class ImportExperiments
    {
        public const string FileName = "experiments.txt";

        public static bool? PreviewMappedGroundPaint { get; private set; }

        internal static Unity.Mathematics.float2? SignBuilderSurvivalPoint { get; private set; }

        public static bool? PreviewBathymetry { get; private set; }

        public static bool KeepVSync { get; private set; }

        /// <summary>Pieces a batch, or 0 for Core's size.</summary>
        public static int BatchSize { get; private set; }

        /// <summary>unchanged=alone: the unchanged retry previews every piece on its own from its first round.</summary>
        public static bool UnchangedAlone { get; private set; }

        /// <summary>unchanged=near: as alone, and later rounds retry only the pieces meeting a piece the round before built.</summary>
        public static bool UnchangedNear { get; private set; }

        /// <summary>
        /// Since 2026-12-01 the Roads Layer is built from permanent course definitions, without the game's
        /// road tool (<see cref="Bridge.PermanentRoadSystem"/>): seconds where the tool took minutes, with
        /// about the same share of pieces the game would refuse in a city. roads=tool goes back to the
        /// road tool (preview, validation, retries). permanent=N sets the pieces a frame; all in one frame
        /// by default, since spreading them over frames dug pits into the terrain.
        /// </summary>
        public static bool RoadsPermanent { get; private set; } = true;
        /// <summary>The same for the Paths Layer and the Rail Layer's tracks; paths=tool and rail=tool go back.</summary>
        public static bool PathsPermanent { get; private set; } = true;
        /// <summary>narrow=on: pieces still lying on a piece alongside after spread=N get a narrower road type.</summary>
        public static bool NarrowOverlaps { get; private set; } = true;
        public static bool RailPermanent { get; private set; } = true;
        public static int PermanentPerFrame { get; private set; } = 500000;
        private const int DefaultParkingBatch = 1_024;
        /// <summary>Ticket #125 measurement (parkingbatch=N): parking stall markings placed a frame.</summary>
        public static int ParkingStallsPerFrame { get; private set; } = DefaultParkingBatch;

        // Repeat medianway=<OSM approach way id> to limit the trial to selected crossings.
        internal static readonly List<string> MedianWays = new List<string>();

        /// <summary>Reads the file; returns what it set, for the log.</summary>
        public static string Read(string folder)
        {
            // Biome tuning of 2026-12-03 is on for every Import; biomes=classic and aridtown=off go back.
            WorldEngine.Core.Ground.GroundPaintTable.SteepFadeStart = WorldEngine.Core.Ground.GroundPaintTable.SteepFadeStartDegrees; WorldEngine.Core.Ground.GroundPaintTable.SteepBare = WorldEngine.Core.Ground.GroundPaintTable.SteepBareDegrees;
            WorldEngine.Core.Import.ClimatePlan.WindEnabled = false; WorldEngine.Core.Import.WaterLook.Enabled = true; WorldEngine.Core.Import.WaterLook.Trial = null; WorldEngine.Core.Import.ParkingAreas.Enabled = false; WorldEngine.Core.Import.ParkingAreas.BuildOne = false; WorldEngine.Core.Import.ParkingAreas.BuildAll = false; WorldEngine.Core.Import.ParkingAreas.Latest = null; // on for every Import since 2026-12-04 (the owner); waterlook=off goes back
            WorldEngine.Core.Trees.TreeClimate.Tuned = true; WorldEngine.Core.Ground.GroundPaintTable.AridTown = new WorldEngine.Core.Ground.GroundPaint(3, 160);
            KeepVSync = false; BatchSize = 0; UnchangedAlone = false; UnchangedNear = false; RoadsPermanent = true; PathsPermanent = true; RailPermanent = true; PermanentPerFrame = 500000; Bridge.PermanentRoadSystem.SpreadCapMetres = 0f; WorldEngine.Core.Import.RoadSpread.CapMetres = 8d; WorldEngine.Core.Import.RoadSpread.SnapMetres = 6d; WorldEngine.Core.Import.RoadSpread.Narrow = true; WorldEngine.Core.Import.RoadSpread.Rounds = 12; WorldEngine.Core.Import.DoubledRoads.Enabled = true; Bridge.PermanentRoadSystem.ForkMoveMetres = 2.5f; Bridge.PermanentRoadSystem.StackMetres = 5d; Bridge.PermanentRoadSystem.SnapMetres = 0f; NarrowOverlaps = true; Bridge.PermanentRoadSystem.SpreadRounds = 12; Bridge.PermanentRoadSystem.ForkLengthMetres = 0f;
            // contacts=relieve: issue #81's relief of road surfaces running into a road they do not join (off by default).
            bool relieve = false;
            PreviewMappedGroundPaint = null;
            WorldEngine.Core.Import.ParkingAreas.ResetLimits(); ParkingStallsPerFrame = DefaultParkingBatch;
            SignBuilderSurvivalPoint = null;
            MedianWays.Clear();
            PreviewBathymetry = null;
            Environment.SetEnvironmentVariable("WORLDENGINE_RELIEVE_CONTACTS", null);
            var set = new List<string>();
            try
            {
                string path = Path.Combine(folder, FileName);
                if (!File.Exists(path)) return "none";
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    int equals = line.IndexOf('=');
                    if (line.Length == 0 || line[0] == '#' || equals <= 0) continue;
                    string name = line.Substring(0, equals).Trim().ToLowerInvariant(), value = line.Substring(equals + 1).Trim().ToLowerInvariant();
                    if (name == "vsync" && value == "keep") { KeepVSync = true; set.Add("vsync=keep"); }
                    else if (name == "unchanged" && value == "alone") { UnchangedAlone = true; set.Add("unchanged=alone"); }
                    else if (name == "unchanged" && value == "near") { UnchangedAlone = true; UnchangedNear = true; set.Add("unchanged=near"); }
                    else if (name == "medianway" && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long way) && way > 0)
                    {
                        MedianWays.Add("osm:way:" + way.ToString(CultureInfo.InvariantCulture));
                        set.Add("medianway=" + value);
                    }
                    else if (name == "contacts" && value == "relieve") { relieve = true; set.Add("contacts=relieve"); }
                    else if (name == "roads" && value == "tool") { RoadsPermanent = false; set.Add("roads=tool"); }
                    else if (name == "forks" && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float forkLength) && forkLength >= 0f && forkLength <= 400f)
                    {
                        Bridge.PermanentRoadSystem.ForkLengthMetres = forkLength; set.Add("forks=" + forkLength.ToString("0.#", CultureInfo.InvariantCulture));
                    }
                    else if (name == "biomes" && value == "tuned") { WorldEngine.Core.Trees.TreeClimate.Tuned = true; set.Add("biomes=tuned"); }
                    else if (name == "biomes" && value == "classic") { WorldEngine.Core.Trees.TreeClimate.Tuned = false; set.Add("biomes=classic"); }
                    else if (name == "steep" && value.Split(':') is string[] sp && sp.Length == 2
                        && double.TryParse(sp[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double steepFade) && double.TryParse(sp[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double steepBare)
                        && steepFade >= 10 && steepBare > steepFade && steepBare <= 89)
                    {
                        WorldEngine.Core.Ground.GroundPaintTable.SteepFadeStart = steepFade; WorldEngine.Core.Ground.GroundPaintTable.SteepBare = steepBare; set.Add("steep=" + value);
                    }
                    else if (name == "waterlook" && WorldEngine.Core.Import.WaterLook.TrialValues(value) != null) { WorldEngine.Core.Import.WaterLook.Trial = value; set.Add("waterlook=" + value); }
                    else if (name == "parking" && value == "on") { WorldEngine.Core.Import.ParkingAreas.Enabled = true; set.Add("parking=on"); }
                    else if (name == "parking" && value == "build") { WorldEngine.Core.Import.ParkingAreas.Enabled = true; WorldEngine.Core.Import.ParkingAreas.BuildOne = true; set.Add("parking=build"); }
                    else if (name == "parking" && value == "all") { WorldEngine.Core.Import.ParkingAreas.Enabled = true; WorldEngine.Core.Import.ParkingAreas.BuildAll = true; set.Add("parking=all"); }
                    else if ((name == "parkinglots" || name == "parkingstalls" || name == "parkingperlot" || name == "parkingbatch")
                        && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parkingValue) && parkingValue >= 1 && parkingValue <= 1_000_000)
                    {
                        if (name == "parkinglots") WorldEngine.Core.Import.ParkingAreas.TrialLotLimit = parkingValue;
                        else if (name == "parkingstalls") WorldEngine.Core.Import.ParkingAreas.TrialStallLimit = parkingValue;
                        else if (name == "parkingperlot") WorldEngine.Core.Import.ParkingAreas.TrialStallsPerLotLimit = parkingValue;
                        else ParkingStallsPerFrame = Math.Min(parkingValue, 4096);
                        set.Add(name + "=" + parkingValue.ToString(CultureInfo.InvariantCulture));
                    }
                    else if (name == "parkingorder" && value == "smallest") { WorldEngine.Core.Import.ParkingAreas.SmallestFirst = true; set.Add("parkingorder=smallest"); }
                    else if (name == "waterlook" && value == "off") { WorldEngine.Core.Import.WaterLook.Enabled = false; set.Add("waterlook=off"); }
                    else if (name == "wind" && value == "on") { WorldEngine.Core.Import.ClimatePlan.WindEnabled = true; set.Add("wind=on"); }
                    else if (name == "mappedground" && (value == "on" || value == "off")) { PreviewMappedGroundPaint = value == "on"; set.Add("mappedground=" + value); }
                    else if (name == "signbuilder-survival" && value.Split(',') is string[] point && point.Length == 2
                        && float.TryParse(point[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) && Math.Abs(x) <= 7200f
                        && float.TryParse(point[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float z) && Math.Abs(z) <= 7200f)
                    {
                        SignBuilderSurvivalPoint = new Unity.Mathematics.float2(x, z);
                        set.Add("signbuilder-survival=" + value);
                    }
                    else if (name == "bathymetry" && (value == "on" || value == "off")) { PreviewBathymetry = value == "on"; set.Add("bathymetry=" + value); }
                    else if (name == "aridtown" && value == "off") { WorldEngine.Core.Ground.GroundPaintTable.AridTown = null; set.Add("aridtown=off"); }
                    else if (name == "aridtown" && value.Length >= 3 && value[1] == ':' && value[0] >= '1' && value[0] <= '4'
                        && int.TryParse(value.Substring(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out int townWeight) && townWeight >= 1 && townWeight <= 255)
                    {
                        WorldEngine.Core.Ground.GroundPaintTable.AridTown = new WorldEngine.Core.Ground.GroundPaint(value[0] - '0', (byte)townWeight); set.Add("aridtown=" + value);
                    }
                    else if (name == "doubled" && value == "off") { WorldEngine.Core.Import.DoubledRoads.Enabled = false; set.Add("doubled=off"); }
                    else if (name == "narrow" && value == "off") { NarrowOverlaps = false; WorldEngine.Core.Import.RoadSpread.Narrow = false; set.Add("narrow=off"); }
                    else if (name == "forkmove" && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float forkMove) && forkMove >= 0f && forkMove <= 10f)
                    {
                        Bridge.PermanentRoadSystem.ForkMoveMetres = forkMove; set.Add("forkmove=" + forkMove.ToString("0.#", CultureInfo.InvariantCulture));
                    }
                    else if (name == "rounds" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rounds) && rounds >= 1 && rounds <= 40)
                    {
                        WorldEngine.Core.Import.RoadSpread.Rounds = rounds; set.Add("rounds=" + rounds.ToString(CultureInfo.InvariantCulture));
                    }
                    else if (name == "snap" && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float snap) && snap >= 0f && snap <= 14f)
                    {
                        WorldEngine.Core.Import.RoadSpread.SnapMetres = snap; set.Add("snap=" + snap.ToString("0.#", CultureInfo.InvariantCulture));
                    }
                    else if (name == "stack" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double stack) && stack >= 0d && stack <= 30d)
                    {
                        Bridge.PermanentRoadSystem.StackMetres = stack; set.Add("stack=" + stack.ToString("0.#", CultureInfo.InvariantCulture));
                    }
                    else if (name == "spread" && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float cap) && cap >= 0f && cap <= 20f)
                    {
                        WorldEngine.Core.Import.RoadSpread.CapMetres = cap; set.Add("spread=" + cap.ToString("0.#", CultureInfo.InvariantCulture));
                    }
                    else if (name == "paths" && value == "tool") { PathsPermanent = false; set.Add("paths=tool"); }
                    else if (name == "rail" && value == "tool") { RailPermanent = false; set.Add("rail=tool"); }
                    else if (name == "permanent" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int perFrame) && perFrame >= 1 && perFrame <= 500000)
                    {
                        PermanentPerFrame = perFrame; set.Add("permanent=" + perFrame.ToString(CultureInfo.InvariantCulture));
                    }
                    else if (name == "batch" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int size) && size >= 16 && size <= 512)
                    {
                        BatchSize = size; set.Add("batch=" + size.ToString(CultureInfo.InvariantCulture));
                    }
                }
            }
            catch (Exception ex)
            {
                KeepVSync = false; BatchSize = 0; UnchangedAlone = false; UnchangedNear = false; RoadsPermanent = true; PathsPermanent = true; RailPermanent = true; PermanentPerFrame = 500000; Bridge.PermanentRoadSystem.SpreadCapMetres = 0f; WorldEngine.Core.Import.RoadSpread.CapMetres = 8d; WorldEngine.Core.Import.RoadSpread.SnapMetres = 6d; WorldEngine.Core.Import.RoadSpread.Narrow = true; WorldEngine.Core.Import.RoadSpread.Rounds = 12; WorldEngine.Core.Import.DoubledRoads.Enabled = true; Bridge.PermanentRoadSystem.ForkMoveMetres = 2.5f; Bridge.PermanentRoadSystem.StackMetres = 5d; Bridge.PermanentRoadSystem.SnapMetres = 0f; NarrowOverlaps = true; Bridge.PermanentRoadSystem.SpreadRounds = 12; Bridge.PermanentRoadSystem.ForkLengthMetres = 0f;
                SignBuilderSurvivalPoint = null;
                WorldEngine.Core.Import.ParkingAreas.ResetLimits(); ParkingStallsPerFrame = DefaultParkingBatch;
                MedianWays.Clear();
                return "unreadable (" + ex.Message + ")";
            }
            if (relieve) Environment.SetEnvironmentVariable("WORLDENGINE_RELIEVE_CONTACTS", "1");
            return set.Count == 0 ? "none" : string.Join(", ", set);
        }
    }

    public sealed partial class ImportSystem
    {
        private bool _pacingChanged;
        private int _vSyncBefore, _frameRateBefore;

        /// <summary>
        /// An Import's speed is frames: every batch of pieces takes a fixed number of them (the
        /// game previews a batch in one frame and applies it in the next). With the game's VSync on,
        /// a frame cannot be shorter than the display's refresh (16.7 ms at 60 Hz: Queenstown's
        /// roads ran at exactly that, 2026-11-30), so while an Import runs the frames are not held
        /// back: Unity's vSyncCount is 0 and its targetFrameRate unlimited (UnityEngine.QualitySettings
        /// and Application). Both are put back when the Import ends, however it ends.
        /// </summary>
        private void StartFramePacing()
        {
            string experiments = ImportExperiments.Read(Path.Combine(Application.persistentDataPath, "WorldEngine"));
            // The Advanced option "Parking lots" builds every lot, as experiments.txt "parking=all" does; the file's own parking line wins.
            if (_wantParkingLots && !WorldEngine.Core.Import.ParkingAreas.Enabled)
            {
                WorldEngine.Core.Import.ParkingAreas.Enabled = true;
                WorldEngine.Core.Import.ParkingAreas.BuildAll = true;
            }
            _pacingChanged = false;
            if (ImportExperiments.KeepVSync)
            {
                ImportLog.Write("Frame pacing: left as the game has it (vSyncCount " + QualitySettings.vSyncCount + ", targetFrameRate " + Application.targetFrameRate + "); experiments: " + experiments);
                return;
            }
            _vSyncBefore = QualitySettings.vSyncCount;
            _frameRateBefore = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            _pacingChanged = true;
            ImportLog.Write("Frame pacing: frames not held back while the Import runs (vSyncCount " + _vSyncBefore + " to 0, targetFrameRate " + _frameRateBefore
                + " to unlimited); experiments: " + experiments);
        }

        private void RestoreFramePacing()
        {
            if (!_pacingChanged) return;
            _pacingChanged = false;
            // If the game set its own values again meanwhile, it shows here.
            ImportLog.Write("Frame pacing: put back (vSyncCount " + QualitySettings.vSyncCount + " to " + _vSyncBefore + ", targetFrameRate " + Application.targetFrameRate + " to " + _frameRateBefore + ")");
            QualitySettings.vSyncCount = _vSyncBefore;
            Application.targetFrameRate = _frameRateBefore;
        }
    }
}
