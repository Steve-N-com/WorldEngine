using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The time estimate (ticket #93): this machine's rates per step are read from the mod's data
    /// folder, the running Import's work is the plan's once it is made, and after a finished Import
    /// the measured step times are blended into the rates and written back. Core decides the
    /// estimate, the wording and the blending; nothing is sent anywhere.
    /// </summary>
    public sealed partial class ImportSystem
    {
        private string _ratesPath = string.Empty;
        private double? _estimateBefore;
        private double? _estimateFromPlan;

        private void LoadRates()
        {
            _ratesPath = Path.Combine(Application.persistentDataPath, "WorldEngine", ImportRates.FileName);
            try
            {
                _panel.Rates = ImportRates.Parse(File.Exists(_ratesPath) ? File.ReadAllText(_ratesPath) : null);
            }
            catch (Exception ex)
            {
                Mod.Log.Warn("WorldEngine could not read the time estimate rates " + _ratesPath + ", using the defaults: " + ex.Message);
                _panel.Rates = ImportRates.Defaults;
            }
        }

        /// <summary>An Import starts: no plan yet, and the estimate shown before the start goes to the log.</summary>
        private void StartTimeEstimate()
        {
            _estimateBefore = PanelModel.EstimateSeconds(_panel);
            _estimateFromPlan = null;
            // Until the plan is made the work is the guess from the place check, so the panel can show a rough time left while planning.
            _panel.Work = PanelModel.GuessedWork(_panel);
            _panel.Times = new StepTimes();
            ImportLog.Write("Time estimate before the start: " + Seconds(_estimateBefore));
        }

        /// <summary>The plan is made: its work replaces the guess.</summary>
        private void UsePlanForEstimate(ImportPlan plan, TimeSpan elapsed)
        {
            WorkUnits work = WorkUnits.FromPlan(plan);
            _panel.Work = work;
            _estimateFromPlan = elapsed.TotalSeconds + TimeEstimate.Seconds(ImportSteps.For(_request!.Layers, _recheckBuiltRoads, ParkingRequested).Where(s => s != ImportStep.Planning), work, _panel.Rates);
            ImportLog.Write("Time estimate from the plan (" + work.RoadPieces + " road, " + work.PathPieces + " path, " + work.TrackPieces + " track pieces, "
                + work.Trees + " trees): " + Seconds(_estimateFromPlan) + " in all");
        }

        /// <summary>
        /// A finished Import: the measured times of the steps that ran in full (not a failed Layer's,
        /// not an unlisted or stopped check of built roads) are blended into this machine's rates and kept.
        /// </summary>
        private void LearnRates(ImportEnd end)
        {
            if (end != ImportEnd.Finished || _panel.Work == null || _estimateFromPlan == null) return;
            _panel.Times.Finish(_importTimer.Elapsed);
            ImportLog.Write("Time taken: " + Seconds(_importTimer.Elapsed.TotalSeconds) + "; estimated before the start " + Seconds(_estimateBefore)
                + ", from the plan " + Seconds(_estimateFromPlan) + "; steps " + string.Join(", ", _panel.Times.Finished.Select(s => s.Key + " "
                + s.Value.ToString("0.0", CultureInfo.InvariantCulture) + " s")));
            IReadOnlyDictionary<ImportStep, double> learnable = TimeEstimate.Learnable(_panel.Times.Finished,
                ImportSteps.For(_request!.Layers, _recheckBuiltRoads, ParkingRequested), _problems, _panel.RoadCheck);
            _panel.Rates = _panel.Rates.Learn(learnable, _panel.Work);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_ratesPath)!);
                File.WriteAllText(_ratesPath, _panel.Rates.ToText(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Mod.Log.Warn("WorldEngine could not save the time estimate rates " + _ratesPath + ": " + ex.Message);
            }
        }

        private static string Seconds(double? seconds) => seconds == null ? "none (the place was not checked)"
            : seconds.Value.ToString("0", CultureInfo.InvariantCulture) + " s (" + PanelTexts.About(seconds.Value) + ")";
    }
}
