using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Colossal.Mathematics;
using Unity.Entities;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    public sealed partial class ImportSystem
    {
        private const int ParkingAreaFrames = 10;
        private const int ParkingSettleFrames = 120;
        private const int ParkingSettleFramesAll = 400;

        private enum ParkingPhase { Pave, Mark, Check }

        private sealed class ParkingRun
        {
            public ParkingRun(ParkingAreas areas, IReadOnlyList<ParkingArea> chosen, World world, bool all)
            {
                Areas = areas;
                All = all;
                Lots = chosen.Select(area => (area, new ParkingLotWriter(world))).ToArray();
            }

            public readonly ParkingAreas Areas;
            public readonly bool All;
            public readonly (ParkingArea Area, ParkingLotWriter Writer)[] Lots;
            public readonly Dictionary<long, (int Linked, string Detail)> Results = new Dictionary<long, (int, string)>();
            public readonly Stopwatch Clock = Stopwatch.StartNew();
            public IReadOnlyList<(Entity Edge, Bezier4x3 Curve, float Width, bool Road)>? Roads;
            public ParkingPhase Phase;
            public int Index, Settle, UnpavedByLimit, StallsLeft = ParkingAreas.TrialStallLimit;
            public bool Prepared;
            public long LastFrame = Stopwatch.GetTimestamp();
            public double LongestFrame;
        }

        private ParkingRun? _parkingRun;
        private bool _parkingFinished;

        private bool ParkingRequested => _request?.Includes(Layer.Roads) == true && (ParkingAreas.BuildOne || ParkingAreas.BuildAll);

        /// <summary>Paving, stall placement and readback run on separate frames, after the Layers.</summary>
        private bool StepParking()
        {
            if (_parkingFinished || !ParkingRequested) return true;
            ShowStep(ImportStep.Parking);
            try
            {
                if (_runner.Busy) return false;
                _runner.ThrowIfFailed();
                if (_parkingRun == null) return BeginParking();

                ParkingRun run = _parkingRun;
                long frame = Stopwatch.GetTimestamp();
                run.LongestFrame = Math.Max(run.LongestFrame, (frame - run.LastFrame) * 1000d / Stopwatch.Frequency);
                run.LastFrame = frame;
                int total = run.Lots.Length - run.UnpavedByLimit;
                int marked = run.Phase == ParkingPhase.Pave ? 0 : run.Phase == ParkingPhase.Mark ? run.Index : total;
                ShowProgress(PanelTexts.ParkingProgress(marked, total));
                ShowStepShare(((int)run.Phase + (total == 0 ? 1d : (double)run.Index / total)) / 3d);
                if (run.Settle > 0)
                {
                    run.Settle--;
                    return false;
                }

                switch (run.Phase)
                {
                    case ParkingPhase.Pave:
                        if (run.Index == total || run.StallsLeft == 0)
                        {
                            run.UnpavedByLimit = run.Lots.Length - run.Index;
                            run.Roads = null;
                            run.Phase = ParkingPhase.Mark;
                            run.Index = 0;
                            run.Settle = ParkingAreaFrames;
                            ImportLog.Write("Parking paving finished after " + run.Clock.ElapsedMilliseconds + " ms");
                            return false;
                        }
                        var paving = run.Lots[run.Index];
                        if (!run.Prepared)
                        {
                            _runner.Queue(() => paving.Writer.Prepare(paving.Area, run.Roads!));
                            run.Prepared = true;
                        }
                        else if (paving.Writer.LayoutReady)
                        {
                            _runner.Queue(() =>
                            {
                                string note = paving.Writer.Build(paving.Area, Math.Min(run.StallsLeft, ParkingAreas.TrialStallsPerLotLimit));
                                if (!run.All || !paving.Writer.Laid) ImportLog.Write(note);
                                if (!paving.Writer.Laid) run.Results[paving.Area.WayId] = (0, note);
                                run.StallsLeft -= paving.Writer.StallCount;
                                run.Index++;
                                run.Prepared = false;
                            });
                        }
                        return false;

                    case ParkingPhase.Mark:
                        if (run.Index == total)
                        {
                            run.Phase = ParkingPhase.Check;
                            run.Index = 0;
                            run.Settle = run.All ? ParkingSettleFramesAll : ParkingSettleFrames;
                            // How much of the markings time is World Engine's own stall code; the rest of each frame is the game's (#125).
                            ImportLog.Write("Parking markings finished after " + run.Clock.ElapsedMilliseconds + " ms; World Engine's stall code took "
                                + run.Lots.Sum(l => l.Writer.PlaceMilliseconds).ToString("0", CultureInfo.InvariantCulture) + " ms over "
                                + run.Lots.Sum(l => l.Writer.PlaceCalls) + " frames, longest " + run.Lots.Max(l => l.Writer.LongestPlaceMilliseconds).ToString("0", CultureInfo.InvariantCulture) + " ms");
                        }
                        else
                        {
                            ParkingLotWriter writer = run.Lots[run.Index].Writer;
                            if (!writer.Laid) run.Index++;
                            else _runner.Queue(() =>
                            {
                                if (!writer.PlaceStalls(ImportExperiments.ParkingStallsPerFrame, out string note)) return;
                                if (!run.All || !writer.Paved) ImportLog.Write(note);
                                run.Index++;
                            });
                        }
                        return false;

                    default:
                        if (run.Index == total) return FinishParking(run);
                        var (area, checkedLot) = run.Lots[run.Index++];
                        if (checkedLot.Paved)
                        {
                            string readback = checkedLot.Check();
                            if (!run.All) ImportLog.Write(readback);
                            string detail = checkedLot.Linked > 0
                                ? FormattableString.Invariant($"{checkedLot.Linked} linked stalls at x {checkedLot.Centre.x:0}, z {checkedLot.Centre.z:0}")
                                : checkedLot.Alive == 0 ? "no stall markings survived" : "no driving connection";
                            detail += FormattableString.Invariant($"; {checkedLot.Alive} stall markings, {checkedLot.Linked} driving links, {checkedLot.Walking} walking links");
                            run.Results[area.WayId] = (checkedLot.Linked, detail);
                        }
                        else if (checkedLot.Laid) run.Results[area.WayId] = (0, "no usable pavement");
                        return false;
                }
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine parking lot trial failed: " + ex);
                return CompleteParking("Parking lot trial failed: " + ex.Message, "trial failed before readback: " + ex.Message);
            }
        }

        private bool BeginParking()
        {
            ParkingAreas? areas = ParkingAreas.Latest;
            if (areas == null) return CompleteParking("Parking lot trial: no mapped surface lots to build");
            bool all = ParkingAreas.BuildAll;
            ParkingArea? first = all ? null : ParkingLotWriter.Choose(areas);
            IReadOnlyList<ParkingArea> chosen = all ? areas.TrialLots
                : first is ParkingArea area ? new[] { area } : Array.Empty<ParkingArea>();
            if (chosen.Count == 0) return CompleteParking("Parking lot trial: " + areas.Areas.Count + " mapped surface lots, none could be laid out");
            var run = _parkingRun = new ParkingRun(areas, chosen, World, all);
            ShowProgress(PanelTexts.ParkingProgress(0, run.Lots.Length));
            ImportLog.Write("Parking step start: " + areas.Areas.Count + " mapped surface lots; " + run.Lots.Length + " selected");
            _runner.Queue(() => run.Roads = ParkingLotWriter.Roads(World.EntityManager));
            return false;
        }

        private bool FinishParking(ParkingRun run)
        {
            var paved = run.Lots.Where(lot => lot.Writer.Paved).ToArray();
            var linked = paved.Where(lot => lot.Writer.Linked > 0).ToArray();
            ParkingLotWriter? example = linked.Select(lot => lot.Writer).FirstOrDefault()
                ?? paved.Select(lot => lot.Writer).FirstOrDefault();
            string where = string.Empty;
            if (example != null)
            {
                try { CameraGoTo.LookAt(World, example.Centre.x, example.Centre.z); }
                catch (InvalidOperationException) { }
                where = "; example at x " + example.Centre.x.ToString("0", CultureInfo.InvariantCulture)
                    + ", z " + example.Centre.z.ToString("0", CultureInfo.InvariantCulture);
            }
            int noPavement = run.Lots.Length - run.UnpavedByLimit - paved.Length;
            string limits = run.All
                ? "; " + (run.Areas.OutsideTrialLimit + run.UnpavedByLimit) + " left out by the trial limit (up to "
                    + ParkingAreas.TrialLotLimit + " lots, " + ParkingAreas.TrialStallLimit + " stalls overall and "
                    + ParkingAreas.TrialStallsPerLotLimit + " per lot); " + run.Areas.LayoutSkipped + " could not be laid out from the map"
                : "; one lot selected for the trial";
            return CompleteParking("Parking lot trial: " + linked.Length + " usable lots out of " + run.Areas.Areas.Count
                + " mapped surface lots; " + (run.Areas.Areas.Count - linked.Length) + " left without usable parking; " + paved.Length + " paved, of which " + (paved.Length - linked.Length) + " had no driving connection; "
                + noPavement + " selected lots had no usable pavement or layout" + limits + "; "
                + paved.Sum(lot => lot.Writer.Linked) + " parking lanes linked to a driving lane, "
                + paved.Sum(lot => lot.Writer.Walking) + " linked to walking lanes; "
                + paved.Sum(lot => lot.Writer.Alive) + " stall markings present, "
                + paved.Sum(lot => lot.Writer.Moved) + " moved by the game, "
                + paved.Sum(lot => lot.Writer.Loose) + " without a built road within reach; "
                + run.Lots.Sum(lot => lot.Writer.StallsTrimmed) + " stalls left off by the trial limit and "
                + paved.Sum(lot => lot.Writer.Crossed) + " left off because a road, path or track crosses them; "
                + "parking step " + run.Clock.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s, longest frame "
                + run.LongestFrame.ToString("0.0", CultureInfo.InvariantCulture) + " ms" + where);
        }

        private bool CompleteParking(string note, string unfinished = "stall limit reached before paving")
        {
            ImportLog.Write(note);
            _report = _report!.WithNote(Layer.Roads, note);
            if (ParkingAreas.BuildAll && ParkingAreas.Latest is ParkingAreas areas)
            {
                var results = _parkingRun?.Results ?? new Dictionary<long, (int, string)>();
                _report = _report.WithNotes(Layer.Roads, areas.TrialNotes(results, unfinished));
            }
            _parkingFinished = true;
            _parkingRun = null;
            ParkingAreas.Latest = null;
            ShowProgress(string.Empty);
            return true;
        }

        private void ResetParking()
        {
            _parkingFinished = false;
            _parkingRun = null;
            ParkingAreas.Latest = null;
        }
    }
}
