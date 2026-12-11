using System;
using System.Linq;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The last step of an Import that built roads: every built road edge is previewed unchanged
    /// under the rules of a city, and the report says how many the game would refuse now (a player
    /// cannot join a road or pipe to those, or to the roads meeting them, without rebuilding them).
    /// </summary>
    public sealed partial class ImportSystem
    {
        private RoadRecheckSystem? _recheck;
        private bool _recheckStarted;
        private bool _recheckDone;

        /// <summary>Advances the re-check by one frame; true when it is done or not wanted (the Developer switch is off).</summary>
        private bool StepRoadRecheck()
        {
            if (_recheckDone || !_recheckBuiltRoads || !_applies.Any(a => a.Layer == Layer.Roads)) return true;
            _recheck ??= World.GetOrCreateSystemManaged<RoadRecheckSystem>();
            if (!_recheckStarted)
            {
                try
                {
                    _recheck.Begin();
                    _recheckStarted = true;
                }
                catch (Exception ex)
                {
                    Mod.Log.Error("WorldEngine road re-check failed to start: " + ex);
                    _recheck.Abandon();
                    return RoadRecheckDone();
                }
            }
            if (_cancel != null && _cancel.IsCancellationRequested) _recheck.RequestStop();
            ShowProgress(PanelTexts.RoadCheckProgress(_recheck.Checked, _recheck.Total, _recheck.RefusedRoads));
            if (_recheck.IsBusy) return false;
            // The finished screen's line about roads that need Anarchy (ticket #94); the report keeps its notes.
            _panel.RoadCheck = new RoadCheckResult(_recheck.Checked, _recheck.Total, _recheck.RefusedRoads);
            try
            {
                foreach (string note in RecheckNotes(_recheck)) _report = _report!.WithNote(Layer.Roads, note);
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine road re-check could not be reported: " + ex);
            }
            return RoadRecheckDone();
        }

        private static System.Collections.Generic.IEnumerable<string> RecheckNotes(RoadRecheckSystem recheck)
        {
            var edges = recheck.Refused.Where(r => r.IsRoad).ToList();
            int others = recheck.Refused.Count(r => r.IsEdge && !r.IsRoad);
            int nodes = recheck.Refused.Count(r => !r.IsEdge);
            if (recheck.Checked < recheck.Total)
                yield return "Re-check of built roads stopped early: " + recheck.Checked + " of " + recheck.Total + " road pieces checked";
            string byReason = string.Join(", ", edges
                .SelectMany(r => r.Reasons.Split(new[] { ", " }, StringSplitOptions.None))
                .GroupBy(x => x).OrderByDescending(g => g.Count()).Select(g => g.Key + " " + g.Count()));
            yield return "Re-check of built roads under the rules of a city: the game would now refuse " + edges.Count + " of " + recheck.Checked
                + " built road pieces" + (edges.Count > 0 ? " (" + byReason + ")" : string.Empty)
                + (others > 0 ? ", and " + others + " paths or tracks meeting them" : string.Empty)
                + (nodes > 0 ? " and " + nodes + " junctions" : string.Empty)
                + (recheck.NoPreview > 0 ? "; " + recheck.NoPreview + " pieces gave no preview" : string.Empty)
                + (recheck.EditorOnlyPieces > 0 ? "; " + recheck.EditorOnlyPieces + " more pieces lie on a surface (a parking lot's pavement) that only the editor treats as solid: a city does not refuse them, the editor does" : string.Empty)
                + ". A player cannot join a road or pipe to such a piece, or to the roads meeting it, without rebuilding it";
            foreach (RoadRecheckSystem.Refusal r in edges.OrderBy(r => r.X).ThenBy(r => r.Z).Take(400))
                yield return "Would be refused now: " + r.Prefab + ", " + r.Length.ToString("F1") + " m, at (" + r.X.ToString("F0") + ", " + r.Z.ToString("F0") + "): " + r.Reasons;
        }

        private bool RoadRecheckDone()
        {
            _recheckStarted = false;
            _recheckDone = true;
            return true;
        }
    }
}
