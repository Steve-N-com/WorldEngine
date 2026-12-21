using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Colossal.UI.Binding;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Panel;
using WorldEngine.Mod.Bridge;
using WorldEngine.Mod.UI;

namespace WorldEngine.Mod.Import
{
    /// <summary>
    /// The finished screen's Go to box (ticket #96): Core resolves what is typed (coordinates, then
    /// the last Import's road names, then the place search inside the generated area, the search on
    /// a background task) and this moves the camera to a latitude and longitude of the last Import
    /// (or, before any plan, of the centre and scale in the panel). Also lists the quick targets Core
    /// planned plus the road ends the game's refusals left open.
    /// </summary>
    public sealed partial class ImportSystem
    {
        private ImportRequest? _goToRequest;
        private GoToPlaces? _goToPlaces;
        private List<GoToTarget> _targets = new List<GoToTarget>();
        private Task<GoToAnswer>? _goToSearch;
        private CancellationTokenSource? _goToSearchCancel;
        private string _goToQuery = string.Empty;

        private void CreateGoToBindings()
        {
            // Payload: what is typed in the Go to box (a street, a landmark or "latitude, longitude").
            AddBinding(new TriggerBinding<string>(WorldEnginePanelSystem.BindingGroup, "goTo", GoToTyped));
        }

        private void UseGoToTargets(ImportRequest request, IReadOnlyList<GoToTarget> targets, RoadsPlan? roads)
        {
            _goToRequest = request;
            _goToPlaces = new GoToPlaces(request, roads);
            _targets = targets.ToList();
            PublishTargets();
        }

        private void AddOpenRoadEndTargets(RoadsPlan plan, IEnumerable<RoadRefusal> refusals)
        {
            if (_goToRequest == null) return;
            _targets = GoToTargets.WithOpenRoadEnds(_targets, _goToRequest, plan, refusals).ToList();
            PublishTargets();
        }

        private void ForgetGoTo()
        {
            _goToRequest = null;
            _goToPlaces = null;
            _targets = new List<GoToTarget>();
            _goToSearchCancel?.Cancel();
            PublishTargets();
        }

        private void PublishTargets()
        {
            _panel.GoToTargets = _targets;
        }

        /// <summary>Coordinates and street names answer at once; any other name starts the place search.</summary>
        private void GoToTyped(string typed)
        {
            if (_goToSearch != null) return;
            GoToPlaces? places = PlacesForGoTo();
            if (places == null)
            {
                _panel.GoToStatus = PanelTexts.GoToNeedsMap;
                return;
            }
            GoToAnswer answer = places.Resolve(typed);
            if (!answer.NeedsSearch)
            {
                GoToAnswered(answer);
                return;
            }
            _goToQuery = answer.Query;
            _goToSearchCancel = new CancellationTokenSource();
            CancellationToken token = _goToSearchCancel.Token;
            string cacheFolder = _cacheFolder, query = answer.Query;
            _goToSearch = Task.Run(async () =>
            {
                using (var source = new DownloadedSourceData(cacheFolder, Network.WindowsHttpHandler.CreateOrManaged(ImportLog.Write), ImportLog.Write))
                    return await places.SearchAsync(query, source, token).ConfigureAwait(false);
            }, token);
            _panel.GoToSearching = true;
            _panel.GoToStatus = answer.Line;
            ImportLog.Write("go to: " + answer.Line);
        }

        /// <summary>Answers the Go to box once its place search has ended; called every frame.</summary>
        private void StepGoToSearch()
        {
            if (_goToSearch == null || !_goToSearch.IsCompleted) return;
            Task<GoToAnswer> done = _goToSearch;
            // A search cancelled by a new map or an Import starting moves nothing, even if it answered.
            bool cancelled = _goToSearchCancel == null || _goToSearchCancel.IsCancellationRequested;
            _goToSearch = null;
            _goToSearchCancel?.Dispose();
            _goToSearchCancel = null;
            _panel.GoToSearching = false;
            if (cancelled)
            {
                _panel.GoToStatus = string.Empty;
                return;
            }
            if (done.Status == TaskStatus.RanToCompletion) GoToAnswered(done.Result);
            else if (!done.IsCanceled && !(done.Exception?.GetBaseException() is OperationCanceledException))
            {
                Mod.Log.Warn("WorldEngine go to search failed: " + done.Exception?.GetBaseException().Message);
                _panel.GoToStatus = PanelTexts.GoToSearchDown(_goToQuery);
            }
        }

        /// <summary>The last Import's places, or before any plan the panel's centre and Scale on the open map; null without a map.</summary>
        private GoToPlaces? PlacesForGoTo()
        {
            if (_goToPlaces != null) return _goToPlaces;
            float mapSize = PlayableWidth();
            if (mapSize <= 0 || !TryNumber(_panel.Latitude, out double latitude) || !TryNumber(_panel.Longitude, out double longitude)) return null;
            try
            {
                return new GoToPlaces(new ImportRequest(latitude, longitude, new[] { Layer.Terrain }, mapSize, _panel.ScalePercent / 100d), null);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        private void GoToAnswered(GoToAnswer answer)
        {
            if (!answer.Found)
            {
                // An unknown name or an empty box: the camera stays where it is.
                _panel.GoToStatus = answer.Line;
                ImportLog.Write("go to: " + answer.Line);
                return;
            }
            string typed = answer.Latitude.ToString("R", CultureInfo.InvariantCulture) + "|" + answer.Longitude.ToString("R", CultureInfo.InvariantCulture);
            GoTo(PanelModel.GoToPayload(typed, _panel), answer.Line);
        }

        /// <summary>
        /// Payload: "latitude|longitude|centreLatitude|centreLongitude|scale"; the centre and scale are used only before any Import.
        /// <paramref name="found"/> names the street or place chosen, before the camera line.
        /// </summary>
        private void GoTo(string payload, string found = "")
        {
            string[] parts = (payload ?? string.Empty).Split('|');
            if (parts.Length < 2 || !TryNumber(parts[0], out double latitude) || !TryNumber(parts[1], out double longitude)
                || latitude < -90 || latitude > 90 || longitude < -180 || longitude > 180)
            {
                // Quote what arrived, so a field holding stale or run-together text is visible.
                string text = PanelTexts.GoToUnreadable(parts.Length > 0 ? parts[0] : "", parts.Length > 1 ? parts[1] : "");
                _panel.GoToStatus = text;
                ImportLog.Write("go to: " + text);
                return;
            }
            try
            {
                ImportRequest? request = _goToRequest;
                if (request == null)
                {
                    float mapSize = PlayableWidth();
                    if (parts.Length < 5 || mapSize <= 0 || !TryNumber(parts[2], out double centreLatitude) || !TryNumber(parts[3], out double centreLongitude)
                        || !TryNumber(parts[4], out double scale))
                    {
                        _panel.GoToStatus = PanelTexts.GoToNeedsMap;
                        return;
                    }
                    request = new ImportRequest(centreLatitude, centreLongitude, new[] { Layer.Terrain }, mapSize, scale);
                }
                Cs2HorizontalCoordinate at = GoToTargets.ToMap(request, latitude, longitude);
                float half = PlayableWidth() / 2f;
                bool outside = half > 0 && (Math.Abs(at.X) > half || Math.Abs(at.Z) > half);
                bool overhead = OverheadView();
                float tilt = overhead ? 90f : CameraGoTo.Tilt;
                float distance = overhead ? 600f : CameraGoTo.Distance;
                float ground = CameraGoTo.LookAt(World, (float)at.X, (float)at.Z, tilt, distance);
                string text = PanelTexts.GoneTo(found, PanelTexts.CameraAt(latitude, longitude, at.X, at.Z, ground, tilt, distance, outside, overhead || _diagnosticTables));
                _panel.GoToStatus = text;
                ImportLog.Write("go to: " + text + (request == _goToRequest ? " (last Import's map)" : " (centre from the panel; no Import yet)"));
            }
            catch (Exception ex)
            {
                Mod.Log.Error("WorldEngine go to failed: " + ex);
                _panel.GoToStatus = PanelTexts.GoToFailed(ex.Message);
            }
        }

        // Read on Go to, so both park views can be taken on the same finished map.
        private static bool OverheadView()
        {
            string path = Path.Combine(UnityEngine.Application.persistentDataPath, "WorldEngine", ImportExperiments.FileName);
            try { return File.Exists(path) && File.ReadLines(path).Any(line => line.Trim() == "camera=overhead"); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool TryNumber(string text, out double value) =>
            double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && !double.IsNaN(value) && !double.IsInfinity(value);

        private static string D(double value) => value.ToString("0.000000", CultureInfo.InvariantCulture);

        private static string F(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
    }
}
