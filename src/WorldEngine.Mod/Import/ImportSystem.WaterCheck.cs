using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Mathematics;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The water check at the end of an Import: the planned lake, river and canal water is placed
    /// again after the last Layer that changes the terrain, filled up to the planned surface over the
    /// ground the game has then; after the water has run for a few seconds the game's own depth is
    /// read at every check point Core planned, and each lake, river and canal is built, approximated
    /// or skipped by the share of its planned water the game holds (<see cref="WaterCoverage"/>).
    /// The same is logged again 5 s and 30 s after the Import ends, to see water drain or spread.
    /// <para>
    /// Why place it again: every road that flattens the terrain makes the game call
    /// WaterSystem.TerrainWillChange (TerrainSystem.UpdateCascades, CS2 1.6.4f1), and the water
    /// simulation then rewrites its water texture from its render texture
    /// (WaterSimulation.RestoreHeightFromHeightmap). The Roads Layer runs straight after the Water
    /// Layer and changes the terrain for many frames, so water placed before it can be lost.
    /// </para>
    /// <para>
    /// The depths come from WaterSystem.GetSurfaceData, the game's CPU copy of WaterTexture; the game
    /// refreshes it only while its water steps run (WaterSystem.CheckReadbacks, every 30 water frames).
    /// </para>
    /// </summary>
    public sealed partial class ImportSystem
    {
        /// <summary>
        /// Seconds of play and frames with the water running to wait before reading the depths. The
        /// game refreshes its CPU copy of the water one 256 x 256 tile of 64 at a time
        /// (BaseDataReader, one readback in flight, CheckReadbacks at most once per water step), so a
        /// full refresh takes at least 64 water steps plus the readback latency; 300 running frames
        /// leave room for a readback of a few frames each.
        /// </summary>
        private const float WaterCheckSeconds = 5f;
        private const int WaterCheckFrames = 300;

        /// <summary>Seconds the check waits for a paused game before it ends without reading the depths.</summary>
        private const float WaterCheckPausedSeconds = 10f;

        /// <summary>Lakes whose deepest planned point is logged with the game's depth there.</summary>
        private const int WaterProbes = 3;

        /// <summary>Seconds after the Import's end at which the check is logged again.</summary>
        private static readonly float[] WaterWatchSeconds = { 5f, 30f };

        private WaterPlan? _waterCheckPlan;
        private bool _waterCheckSeeded;
        private float _waterCheckLeft;
        private int _waterCheckFrames;
        private float _waterCheckPaused;
        private float[]? _previousDepths;
        private int _nextDepthSample;

        private WaterPlan? _waterWatchPlan;
        private float _waterWatchClock;
        private int _waterWatchNext;

        /// <summary>Starts the water check when the Import placed inland water; called when the Water Layer is applied.</summary>
        private void PlanWaterCheck(WaterPlan water)
        {
            _waterCheckPlan = water.HasInlandWater && !_inlandWriter.UsesLegacyWater ? water : null;
            _waterCheckSeeded = false;
            _waterWatchPlan = null;
        }

        /// <summary>One frame of the water check; true when it is done (or there is none).</summary>
        private bool StepWaterCheck()
        {
            WaterPlan? water = _waterCheckPlan;
            if (water == null) return true;
            if (!_waterCheckSeeded)
            {
                _waterCheckSeeded = true;
                _waterCheckLeft = WaterCheckSeconds;
                _waterCheckFrames = 0;
                _previousDepths = null;
                _nextDepthSample = WaterCheckFrames / 2;
                _waterCheckPaused = 0f;
                ShowProgress(PanelTexts.WaterRecheckProgress);
                try
                {
                    int cells = _inlandWriter.SeedWater(water, true, out int changed);
                    _seaWriter.RefillSea();
                    _inlandWriter.StartSettling();
                    ImportLog.Write("water check: water placed again in " + cells + " cells after the last Layer that changes the terrain, filled to the planned surface over the game's ground ("
                        + changed + " cells differ from the planned depth by more than 0.5 m); " + _inlandWriter.SimulationState());
                }
                catch (Exception ex)
                {
                    ImportLog.Write("water check: could not place the water again: " + ex.Message);
                }
                return false;
            }
            if (!_inlandWriter.WaterRunning)
            {
                // The depths are refreshed only while the game's water steps run. With the editor paused
                // they never do, so the wait has a limit (public issue 1: an Import waited 131 minutes here).
                _waterCheckPaused += UnityEngine.Time.unscaledDeltaTime;
                if (_waterCheckPaused < WaterCheckPausedSeconds)
                {
                    ShowProgress(PanelTexts.WaterRecheckPausedProgress);
                    return false;
                }
                _waterCheckPlan = null;
                ImportLog.Write("water check skipped: the water did not run for " + WaterCheckPausedSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture)
                    + " s (" + _inlandWriter.SimulationState() + "); the lakes and rivers were placed again but their depth was not read");
                _report = _report!.WithNote(Layer.Water, PanelTexts.WaterCheckSkippedNote);
                return true;
            }
            _waterCheckPaused = 0f;
            _waterCheckFrames++;
            _waterCheckLeft -= UnityEngine.Time.unscaledDeltaTime;
            // Keep the original readback floor. Allow at most two additional half-windows,
            // and no extra wait at low frame rates once the first check takes 30 seconds.
            if (_waterCheckFrames < _nextDepthSample) return false;
            bool ready = _waterCheckFrames >= WaterCheckFrames && _waterCheckLeft <= 0f;
            bool settled = false;
            try
            {
                var points = WaterCoverage.Points(water);
                if (points.Count > 0)
                {
                    float[] current = _inlandWriter.SampleDepths(points.Select(p => new float2((float)p.X, (float)p.Z)).ToList());
                    settled = _previousDepths != null && WaterCoverage.Settled(_previousDepths, current);
                    _previousDepths = current;
                }
                if (!ready || (points.Count > 0 && !settled && _waterCheckFrames < 2 * WaterCheckFrames
                    && WaterCheckSeconds - _waterCheckLeft < 30f))
                {
                    _nextDepthSample = _waterCheckFrames + WaterCheckFrames / 2;
                    return false;
                }
            }
            catch (Exception ex)
            {
                ImportLog.Write("water stability sample unavailable: " + ex.Message);
                if (!ready) { _nextDepthSample = _waterCheckFrames + WaterCheckFrames / 2; return false; }
            }
            _waterCheckPlan = null;
            _previousDepths = null;
            string status = settled ? "Water depths settled at the sampled points" : "Water stability unconfirmed at the end of the check";
            ImportLog.Write(status + " after " + _waterCheckFrames + " running frames");
            _report = _report!.WithNote(Layer.Water, status);
            try
            {
                var dry = WaterCoverage.DryPoints(water).ToArray();
                if (dry.Length > 0)
                {
                    string note = WaterCoverage.DryReport(dry, _inlandWriter.SampleDepths(dry.Select(p => new float2((float)p.X, (float)p.Z)).ToList()));
                    ImportLog.Write(note);
                    _report = _report!.WithNote(Layer.Water, note);
                }
            }
            catch (Exception ex) { ImportLog.Write("dry land check failed: " + ex.Message); }
            try
            {
                IReadOnlyList<WaterCoverageResult> results = MeasureWater(water, "at the end of the Import");
                _report = _report!.WithWaterCoverage(results);
                _waterWatchPlan = water;
                _waterWatchClock = 0f;
                _waterWatchNext = 0;
            }
            catch (Exception ex) { ImportLog.Write("water check failed: " + ex.Message); }
            return true;
        }

        /// <summary>Called every frame: logs the water check again at 5 s and 30 s after the Import ended.</summary>
        private void StepWaterWatch()
        {
            WaterPlan? water = _waterWatchPlan;
            if (water == null || _step != Step.Idle) return;
            _waterWatchClock += UnityEngine.Time.unscaledDeltaTime;
            if (_waterWatchClock < WaterWatchSeconds[_waterWatchNext]) return;
            float at = WaterWatchSeconds[_waterWatchNext];
            if (++_waterWatchNext >= WaterWatchSeconds.Length) _waterWatchPlan = null;
            try { MeasureWater(water, at.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " s after the end of the Import"); }
            catch (Exception ex) { ImportLog.Write("water watch failed: " + ex.Message); _waterWatchPlan = null; }
        }

        /// <summary>Reads the game's depth at every check point and logs one line per lake, river and canal.</summary>
        private IReadOnlyList<WaterCoverageResult> MeasureWater(WaterPlan water, string when)
        {
            IReadOnlyList<WaterCheckPoint> points = WaterCoverage.Points(water);
            float[] depths = _inlandWriter.SampleDepths(points.Select(p => new float2((float)p.X, (float)p.Z)).ToList());
            IReadOnlyList<WaterCoverageResult> results = WaterCoverage.Measure(water, depths);
            ImportLog.Write("water check " + when + ": " + results.Count(r => r.Outcome == Outcome.Built) + " of " + results.Count
                + " lakes, rivers and canals hold at least " + (WaterCoverage.BuiltShare * 100).ToString("0", System.Globalization.CultureInfo.InvariantCulture)
                + "% of their planned water (" + points.Count + " points read; " + _inlandWriter.SimulationState() + ")"
                + string.Concat(results.Select(r => "\n  " + WaterCoverage.Describe(r)))
                + DescribeProbes(water)
                + DescribeCentres(water));
            return results;
        }

        /// <summary>
        /// The game's depth on the centre line of every river, creek and canal
        /// (<see cref="WaterCoverage.CentreProbes"/>): one line each, so one run shows which creeks hold water.
        /// </summary>
        private string DescribeCentres(WaterPlan water)
        {
            IReadOnlyList<WaterCentreProbe> probes = WaterCoverage.CentreProbes(water);
            if (probes.Count == 0) return string.Empty;
            float[] depths = _inlandWriter.SampleDepths(probes.Select(p => new float2((float)p.X, (float)p.Z)).ToList());
            return string.Concat(WaterCoverage.DescribeCentres(probes, depths).Select(line => "\n  " + line));
        }

        /// <summary>
        /// The game's own readback (WaterSystem.GetSurfaceData, as road placement reads it) at the
        /// deepest planned point of the <see cref="WaterProbes"/> largest lakes: depth, the water
        /// surface it makes over the game's ground, and the plan.
        /// </summary>
        private string DescribeProbes(WaterPlan water)
        {
            List<(WaterBody Body, WaterCheckPoint Point)> probes = water.Bodies
                .Where(b => b.Kind == WaterBodyKind.Lake && b.CheckPoints.Count > 0)
                .OrderByDescending(b => b.PlannedCells)
                .Take(WaterProbes)
                .Select(b => (b, b.CheckPoints.OrderByDescending(p => p.PlannedDepthMetres).First()))
                .ToList();
            if (probes.Count == 0) return string.Empty;
            var at = probes.Select(p => new float2((float)p.Point.X, (float)p.Point.Z)).ToList();
            float[] depths = _inlandWriter.SampleDepths(at);
            float[] ground = _inlandWriter.SampleGround(at);
            float sea = _inlandWriter.SeaLevel;
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < probes.Count; i++)
            {
                double plannedSurface = water.SeedSurfaceAt(probes[i].Point.X, probes[i].Point.Z) + sea;
                text.Append("\n  probe ").Append(probes[i].Body.Feature).Append(" centre (").Append(Fm(probes[i].Point.X)).Append(", ").Append(Fm(probes[i].Point.Z))
                    .Append("): game depth ").Append(Fm(depths[i])).Append(" m (planned ").Append(Fm(probes[i].Point.PlannedDepthMetres))
                    .Append(" m), water surface ").Append(Fm(ground[i] + depths[i])).Append(" (planned ").Append(Fm(plannedSurface))
                    .Append("), ground ").Append(Fm(ground[i]));
            }
            return text.ToString();
        }

        private static string Fm(double value) => value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    }
}
