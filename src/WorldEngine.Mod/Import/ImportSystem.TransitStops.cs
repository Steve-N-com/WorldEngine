using System;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.Bridge;

namespace WorldEngine.Mod.Import
{
    public sealed partial class ImportSystem
    {
        private TransitStopSystem? _transitStops;
        private bool _transitStopsStarted;

        private bool PrepareTransitStops()
        {
            try
            {
                _transitStops ??= World.GetOrCreateSystemManaged<TransitStopSystem>();
                _transitStops.RememberExistingEdges();
                return true;
            }
            catch (Exception ex)
            {
                string reason = "could not identify roads and tracks already on the map: " + ex.Message;
                Mod.Log.Error("WorldEngine Transit stops setup failed: " + ex);
                _report = _report!.WithLayerNotApplied(Layer.TransitStops, reason);
                AddProblems(new[] { new LayerProblem(Layer.TransitStops, reason, whilePlanning: false) });
                return false;
            }
        }

        private bool ApplyTransitStops(TransitStopsPlan plan)
        {
            if (!_transitStopsStarted)
            {
                if (!RoadCullPatch.IsActive())
                {
                    _report = _report!.WithLayerNotApplied(Layer.TransitStops, "the road-cull patch is unavailable for the edge updates");
                    return true;
                }
                _transitStops!.Begin(plan, _cancel!.Token);
                _transitStopsStarted = true;
            }
            ShowProgress(_transitStops!.Progress);
            if (_transitStops.IsBusy) return false;

            if (_transitStops.Failure is string failure)
                _report = _report!.WithLayerNotApplied(Layer.TransitStops, failure);
            _report = _report!.WithFeatureOutcomes(Layer.TransitStops, _transitStops.Outcomes);
            TransitStopsDone();
            return true;
        }

        private bool StopTransitStops()
        {
            if (!_transitStopsStarted) return false;
            _transitStops!.RequestStop();
            return true;
        }

        private void TransitStopsDone()
        {
            _transitStops?.Abandon();
            _transitStopsStarted = false;
        }
    }
}
