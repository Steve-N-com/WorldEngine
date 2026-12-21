using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    /// <summary>The Roads Layer step of an Import: hands the planned roads to the game after terrain.</summary>
    public sealed partial class ImportSystem
    {
        // Frames to wait after the terrain write so road heights are sampled from the new terrain.
        private const int FramesAfterTerrain = 10;

        private RoadSubmissionSystem? _roads;
        private RoadSubmissionSystem.RoadWarningSnapshot? _roadWarnings;
        private int _roadWarningFrames;
        private int _roadsWait;
        private bool _roadsStarted;

        /// <summary>The vanilla types and this Import's usable Road Builder types.</summary>
        private RoadCatalogue? ReadRoadCatalogue()
        {
            try
            {
                RoadCatalogue catalogue = new RoadPrefabCapabilityInspector(World).BuildCatalogue()
                    .WithRoadBuilderTypes(_roadBuilderTypes.Values.Select(t => t.Road), ImportExperiments.MedianWays);
                if (_roadBuilderCataloguePath is { } path)
                {
                    try { File.WriteAllText(path, catalogue.ToText()); }
                    catch (Exception ex) { ImportLog.Write("Road Builder catalogue export failed: " + FirstLine(ex)); }
                }
                return catalogue;
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine could not read the road catalogue: " + ex);
                return null;
            }
        }

        /// <summary>
        /// Advances the Roads Layer by one frame; true when it is done. Whichever way the Layer ends
        /// (done, failed, cancelled), the placement errors switched off for it are back on.
        /// </summary>
        private bool ApplyRoads(RoadsPlan plan)
        {
            try
            {
                bool done = StepRoads(plan);
                if (done) _roads?.RestorePlacementErrors();
                return done;
            }
            catch
            {
                // The Layer is reported not applied; roads still being handed over stop now.
                _roads?.Abandon("the Roads Layer failed while being applied");
                throw;
            }
        }

        private Game.City.CityConfigurationSystem CityConfig => World.GetOrCreateSystemManaged<Game.City.CityConfigurationSystem>();

        // CS2 saves the side with the map. Set it before lane creation, without flipping
        // the mapped one-way edges or changing the player's New Game preferences.
        private void SetTrafficSide(RoadsPlan plan)
        {
            var city = CityConfig;
            if (city.leftHandTraffic != plan.LeftHandTraffic)
            {
                if (!_editorMap || !_existingEdges.IsEmpty)
                    throw new InvalidOperationException("Cannot change traffic side once a network exists.");
                city.leftHandTraffic = plan.LeftHandTraffic;
            }
            string note = "Traffic side: " + (city.leftHandTraffic ? "left" : "right") + ". Choose the same side in New Game.";
            _report = _report!.WithNote(Layer.Roads, note);
            ImportLog.Write(note);
        }

        private bool StepRoads(RoadsPlan plan)
        {
            if (plan.Submissions.Count == 0) return Done();
            if (ImportExperiments.RoadsPermanent) return StepPermanentRoads(plan);
            _roads ??= World.GetOrCreateSystemManaged<RoadSubmissionSystem>();

            if (!_roadsStarted)
            {
                if (_roadsWait++ < FramesAfterTerrain) return false;
                // Without the road-cull patch a large network can crash the game; roads then run
                // only while the guard can watch the game's cull list (RoadSubmissionSystem).
                bool patch = RoadCullPatch.IsActive();
                bool watched = ImportLog.TryReadCullList(World, out int length, out int capacity, out string error);
                ImportLog.Write("roads start: " + plan.Submissions.Count + " submissions; road-cull patch " + (patch ? "active" : "NOT active (" + RoadCullPatch.Status + ")")
                    + "; cull list " + (watched ? length + "/" + capacity : "unreadable (" + error + ")"));
                if (!patch && !watched)
                {
                    _report = _report!.WithLayerNotApplied(Layer.Roads, "WorldEngine's road-cull patch is not active (" + RoadCullPatch.Status
                        + ") and the game's road-cull list cannot be watched (" + error + "); building roads without either can crash the game");
                    return Done();
                }
                try
                {
                    SetTrafficSide(plan);
                    _roads.Begin(plan, patch, census: _roadCensus, diagnosticTables: _diagnosticTables);
                    _roadsStarted = true;
                }
                catch (Exception ex)
                {
                    Mod.Log.Error("WorldEngine roads apply failed: " + ex);
                    _report = _report!.WithLayerNotApplied(Layer.Roads, ex.Message);
                    return Done();
                }
            }

            ShowProgress(_roads.Progress);
            ShowStepShare(_roads.Share);
            if (_roads.IsBusy) return false;
            _roadWarnings = _roads.TakeRoadWarningSnapshot();
            _roadWarningFrames = 0;
            _report = _report!.WithRoadsRefused(plan, _roads.Refusals, _roads.Forced, alternatives: _roads.AcceptedAlternatives);
            foreach (string note in _roads.AlternativeRoundNotes) _report = _report.WithNote(Layer.Roads, note);
            _report = _report.WithNote(Layer.Roads, _roads.UnjoinedRoadEnds ?? "Road ends on another road’s interior without a junction could not be checked.");
            if (_roadWarnings == null && !_stopping)
                _report = _report.WithNote(Layer.Roads, "The game's road notification icons could not be checked after placement.");
            AddOpenRoadEndTargets(plan, _roads.Refusals);
            ImportLog.Write("roads: " + RoadsReport.NotBuilt(_roads.Refusals).Count + " planned pieces not built at all, "
                + _roads.Forced.Count + " forcings (" + System.Linq.Enumerable.Count(_roads.Forced, f => f.Reason == RoadsReport.ForcedShapeReason) + " invalid shape"
                + (plan.ForceInvalidShape ? string.Empty : ", forcing turned off") + ", " + System.Linq.Enumerable.Count(_roads.Forced, f => f.Reason == RoadsReport.ForcedWaterReason) + " in water"
                + (plan.ForceInWater ? string.Empty : ", forcing turned off") + "), "
                + RoadsReport.OpenEnds(plan, _roads.Refusals) + " road ends left open by refusals; bridges: " + plan.BridgesPlanned + " planned, "
                + plan.BridgesSkipped + " left out by the plan, " + System.Linq.Enumerable.Count(_roads.Refusals, r => r.Submission.Level > 0) + " raised pieces refused by the game"
                + "; tunnels: " + plan.TunnelsPlanned + " planned, " + plan.TunnelsSkipped + " left out by the plan, "
                + System.Linq.Enumerable.Count(_roads.Refusals, r => r.Submission.Level < 0) + " lowered pieces refused by the game");
            // Whether the ground roads sit on the ground (ticket #75); a failed check never stops the Import.
            try { ImportLog.Write(RoadGroundCheck.Line(World) + "; the plan lowered " + System.Linq.Enumerable.Count(plan.Submissions, s => s.Level < 0) + " pieces"); }
            catch (Exception ex) { ImportLog.Write("road ground check failed: " + ex.Message); }
            return Done();
        }

        private bool StepRoadWarnings()
        {
            if (_roadWarnings == null || _roads == null) return true;
            // The next modification passes regenerate lanes, then ConnectionWarningSystem and
            // IconCommandSystem run before ModificationEndBarrier plays back the icons.
            if (_roadWarningFrames++ < 2) return false;
            try
            {
                // The report notes always; the road-warnings table only with the diagnostic tables on.
                foreach (string note in _roads.ExportRoadWarnings(_roadWarnings, _diagnosticTables ? _reportFolder : null, _request!.MapSizeMetres))
                    _report = _report!.WithNote(Layer.Roads, note);
            }
            catch (Exception ex)
            {
                ImportLog.Write("road notification read-back failed: " + ex.Message);
                _report = _report!.WithNote(Layer.Roads, "The game's road notification icons could not be read.");
            }
            _roadWarnings = null;
            return true;
        }

        /// <summary>
        /// On Cancel: roads being handed over stop at the next batch boundary and the rest are
        /// reported as cancelled (true); roads not yet begun are dropped (false).
        /// </summary>
        private bool StopRoads()
        {
            if (!_roadsStarted || _roads == null) return false;
            _roads.RequestStop();
            return true;
        }

        private bool Done()
        {
            _roadsWait = 0;
            _roadsStarted = false;
            return true;
        }

        private PermanentRoadSystem? _permanentRoads;
        /// <summary>The plan being applied: its tracks and paths are built in one frame with the roads.</summary>
        private ImportPlan? _alongPlan;
        private bool _permanentStarted;

        /// <summary>The experiment for another network (paths, tracks): its pieces as permanent definitions; true when done.</summary>
        private bool StepPermanentNetwork(RoadsPlan network, Layer layer, string what)
        {
            _permanentRoads ??= World.GetOrCreateSystemManaged<PermanentRoadSystem>();
            if (!_permanentStarted && _permanentRoads.BuiltAlong(what, out string together))
            {
                _report = _report!.WithNote(layer, together);
                return true;
            }
            if (!_permanentStarted)
            {
                if (_permanentRoads.IsBusy) return false;
                try
                {
                    _permanentRoads.Begin(network.Submissions, ImportExperiments.PermanentPerFrame, what);
                    _permanentStarted = true;
                }
                catch (Exception ex)
                {
                    Mod.Log.Error("WorldEngine permanent " + what + " failed: " + ex);
                    _report = _report!.WithLayerNotApplied(layer, ex.Message);
                    return true;
                }
            }
            ShowProgress(_permanentRoads.Progress);
            ShowStepShare(_permanentRoads.Share);
            if (_permanentRoads.IsBusy) return false;
            _permanentStarted = false;
            _report = _report!.WithNote(layer, _permanentRoads.Result);
            return true;
        }

        /// <summary>The experiment roads=permanent: every planned piece as a permanent definition, no preview.</summary>
        private bool StepPermanentRoads(RoadsPlan plan)
        {
            _permanentRoads ??= World.GetOrCreateSystemManaged<PermanentRoadSystem>();
            if (!_roadsStarted)
            {
                if (_roadsWait++ < FramesAfterTerrain) return false;
                try
                {
                    // The tracks and paths this Import will build go to the game in the same frame as the roads.
                    var along = new List<(string, IReadOnlyList<RoadSubmission>)>();
                    if (ImportExperiments.RailPermanent && _alongPlan?.Rail != null) along.Add(("rail", _alongPlan.Rail.Tracks.Submissions));
                    if (ImportExperiments.PathsPermanent && _alongPlan?.Paths != null) along.Add(("paths", _alongPlan.Paths.Network.Submissions));
                    SetTrafficSide(plan);
                    _permanentRoads.Begin(plan.Submissions, ImportExperiments.PermanentPerFrame, "roads", ImportExperiments.NarrowOverlaps ? plan.NarrowForShape : (Func<RoadSubmission, RoadSubmission?>?)null, along);
                    _roadsStarted = true;
                }
                catch (Exception ex)
                {
                    Mod.Log.Error("WorldEngine permanent roads failed: " + ex);
                    _report = _report!.WithLayerNotApplied(Layer.Roads, ex.Message);
                    return Done();
                }
            }
            ShowProgress(_permanentRoads.Progress);
            ShowStepShare(_permanentRoads.Share);
            if (_permanentRoads.IsBusy) return false;
            _report = _report!.WithNote(Layer.Roads, _permanentRoads.Result);
            try { ImportLog.Write(RoadGroundCheck.Line(World)); }
            catch (Exception ex) { ImportLog.Write("road ground check failed: " + ex.Message); }
            return Done();
        }
    }
}
