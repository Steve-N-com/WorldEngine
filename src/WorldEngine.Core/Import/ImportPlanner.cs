using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Geometry;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The plan seam: every Import decision is made here, without the game. The Mod asks for a plan,
    /// applies it, and shows the report.
    /// </summary>
    public static class ImportPlanner
    {
        /// <summary>
        /// Plans an Import. Never throws because a download or a Layer failed: that Layer is left out
        /// of the plan and the report says why. Only cancellation and invalid arguments throw.
        /// Layers the request does not include send no requests and are not in the report.
        /// </summary>
        /// <param name="request">Where, at what scale, and which Layers.</param>
        /// <param name="source">Where source data comes from: downloads in the game, a recording in tests.</param>
        /// <param name="progress">Receives a short description of the current step, or null.</param>
        public static async Task<ImportResult> PlanAsync(ImportRequest request, ISourceData source, IProgress<string>? progress, CancellationToken token)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (source == null) throw new ArgumentNullException(nameof(source));

            MapCoordinateContext context = MapCoordinateContext.CreateSquare(
                request.Centre, request.RealWorldWidthMetres, 0d, request.Scale);
            var timing = new ImportPlanningTiming.Recorder(source);
            source = timing;
            var layers = new LayerBoundary(request, token, timing);
            var planClock = Stopwatch.StartNew();
            PlanTiming.Log = request.Log;

            // The road download (OpenStreetMap, else the map tiles) needs nothing planned before it:
            // it starts now and runs while the water and terrain download and plan.
            Task<AcquiredRoads>? roadData = null;
            if ((request.Includes(Layer.Roads) || request.Includes(Layer.Rail)) && request.RoadCatalogue != null)
                roadData = Timed(request, "download road data", RoadsLayer.Acquire(request, context, source, progress, token), a => a.Source + (a.Dataset == null ? ", none" : string.Empty));

            // Only placement needs the road, path and rail outlines. Fetch the tiles now,
            // keeping even a synchronous cache read off the road planner's thread.
            var fenceNotes = new List<string>();
            var fenceClock = Stopwatch.StartNew();
            var fenceData = layers.PlanAsync(Layer.Fences, _ => Task.Run(
                () => FencesLayer.FetchAsync(request, context, source, fenceNotes, token), token), "download");

            var climateNotes = new List<string>();
            Task<ClimatePlan?> climatePlan = layers.PlanAsync(Layer.Climate,
                entries => ClimateLayer.PlanAsync(request.Centre, source, entries, climateNotes, token));

            // Water data first: the ocean decides whether the terrain is fitted for a coast, and the
            // water Layer carves the sea floor into the terrain. Without the water Layer the terrain
            // judges the coast from elevation alone. Water does not need terrain: without it the sea
            // is planned uncarved.
            async Task<(WaterPlan?, TerrainPlan?)> PlanGround()
            {
                WaterLayer? fetched = await layers.PlanAsync(Layer.Water, _ => WaterLayer.FetchAsync(context, source, true, progress, token), "download").ConfigureAwait(false);
                TerrainPlan? planned = await layers.PlanAsync(Layer.Terrain, entries => TerrainLayer.PlanAsync(request, context, source, progress, entries, token, fetched)).ConfigureAwait(false);
                return (await layers.PlanAsync(Layer.Water, entries => Task.FromResult(fetched?.Plan(entries))).ConfigureAwait(false), planned);
            }
            // Ticket #89: the roads are read, split at junctions and cleaned up while the water and
            // terrain are planned (on another thread): they need neither before their bridges and tunnels.
            Task<(WaterPlan?, TerrainPlan?)> groundPlan = Task.Run(PlanGround, token);
            AcquiredRoads? transport = null;
            RoadsPlan? roads = await layers.PlanAsync(Layer.Roads, entries => RoadsLayer.PlanAsync(request, context, source, progress, entries, token, groundPlan, a => transport = a, roadData)).ConfigureAwait(false);
            (WaterPlan? waterPlan, TerrainPlan? terrain) = await groundPlan.ConfigureAwait(false);
            if (roads != null) layers.Note(Layer.Roads, roads.DoubledNote);
            if (roads != null) layers.Note(Layer.Roads, roads.SpreadNote);
            if (transport == null && roadData != null && request.Includes(Layer.Rail)) transport = await roadData.ConfigureAwait(false);
            if (roads != null) layers.Note(Layer.Roads, roads.SourceNote);
            if (roads != null) layers.Note(Layer.Roads, roads.StreetScoreNote);
            if (roads != null) layers.Note(Layer.Roads, roads.HighwayScoreNote);
            if (roads?.ScaleAdvice != null) layers.Note(Layer.Roads, roads.ScaleAdvice.ReportLine(request.MapSizeMetres));
            // The street-tree fetch needs only the area. Match its trees to the road pieces after
            // the rail and path plans, which can alter the roads the upgrades will use.
            Task<StreetTrees>? streetTrees = request.Includes(Layer.Trees) || (request.Includes(Layer.RoadUpgrades) && roads?.SourceDataset != null)
                ? StreetTrees.DownloadAsync(context, source, token) : null;
            // Parking lots on trial (experiments.txt "parking=on"): planned and reported only, nothing is built yet.
            if (ParkingAreas.Enabled && request.Includes(Layer.Roads))
            {
                try
                {
                    ParkingAreas parking = await ParkingAreas.DownloadAsync(context, source, token).ConfigureAwait(false);
                    // Lots with no built aisle get aisle roads here, before anything else is planned on the roads (parking=all only).
                    if (ParkingAreas.BuildAll)
                    {
                        ParkingAreas trial = parking.LimitTrial();
                        if (roads != null && request.RoadCatalogue != null)
                        {
                            string aisles = string.Empty;
                            layers.Amend(Layer.Roads, entries => aisles = ParkingAisles.Apply(roads, trial, request.RoadCatalogue, entries,
                                terrain == null ? (Func<double, double, double>?)null : terrain.HeightAt, waterPlan, request.MapSizeMetres / 2d,
                                note => layers.Note(Layer.Roads, note)));
                            layers.Note(Layer.Roads, aisles);
                        }
                    }
                    layers.Note(Layer.Roads, parking.ReportLine());
                }
                catch (System.IO.IOException ex) { layers.Note(Layer.Roads, "Parking lots: the OpenStreetMap download failed (" + ex.Message + ")"); }
            }
            // Rail and tram from the same download, right after the roads: tram lines along streets put tram tracks on them.
            RailPlan? rail = await layers.PlanAsync(Layer.Rail, entries => RailLayer.PlanAsync(request, context, source, progress, entries, token, transport, roads, waterPlan, terrain)).ConfigureAwait(false);
            if (rail?.StreetEndNote != null) layers.Note(Layer.Rail, rail.StreetEndNote);
            if (rail?.ClearanceNote != null) layers.Note(Layer.Rail, rail.ClearanceNote);
            if (rail?.TrackEnds != null) layers.Note(Layer.Rail, rail.TrackEnds.ToString());
            // Paths after the roads and rail, joined to them where they meet at grade; they reuse the roads' download.
            var pathNotes = new List<string>();
            PathsPlan? paths = await layers.PlanAsync(Layer.Paths, entries => PathsLayer.PlanAsync(request, context, source, progress, entries, pathNotes, token, roads, waterPlan, terrain, rail, transport?.OverpassFailure ?? string.Empty)).ConfigureAwait(false);
            foreach (string note in pathNotes) layers.Note(Layer.Paths, note);
            if (roads != null && waterPlan != null && terrain != null && request.RoadCatalogue != null)
                using (PlanTiming.Time("Water", "keep the graded roads dry"))
                    layers.Amend(Layer.Water, entries => FinalRoadWater.Apply(roads, request.RoadCatalogue, waterPlan, terrain, entries, token));
            // Road names need the Roads Layer; without it they are reported as skipped.
            RoadNamesPlan? names = await layers.PlanAsync(Layer.RoadNames, entries => Task.FromResult(RoadNamesReport.Plan(request.Includes(Layer.Roads), roads, entries))).ConfigureAwait(false);
            // Traffic control needs the Roads Layer too: signals and signs are attached to its junctions.
            var trafficNotes = new List<string>();
            TrafficControlPlan? traffic = await layers.PlanAsync(Layer.TrafficControl, entries => Task.FromResult(TrafficControlLayer.Plan(request.Includes(Layer.Roads), roads, request.Scale, request.MapSizeMetres, entries, trafficNotes))).ConfigureAwait(false);
            foreach (string note in trafficNotes) layers.Note(Layer.TrafficControl, note);
            // Cul-de-sacs need the Roads Layer: the turning circles go on its road ends.
            var culDeSacNotes = new List<string>();
            CulDeSacsPlan? culDeSacs = await layers.PlanAsync(Layer.CulDeSacs, entries => Task.FromResult(CulDeSacsLayer.Plan(request.Includes(Layer.Roads), roads, request.RoadCatalogue, request.Scale, request.MapSizeMetres, entries, culDeSacNotes))).ConfigureAwait(false);
            foreach (string note in culDeSacNotes) layers.Note(Layer.CulDeSacs, note);
            // Roundabouts need the Roads Layer: it collapsed the small rings to one junction each.
            var roundaboutNotes = new List<string>();
            RoundaboutsPlan? roundabouts = await layers.PlanAsync(Layer.Roundabouts, entries => Task.FromResult(RoundaboutsLayer.Plan(request.Includes(Layer.Roads), roads, request.RoadCatalogue, request.Scale, entries, roundaboutNotes))).ConfigureAwait(false);
            foreach (string note in roundaboutNotes) layers.Note(Layer.Roundabouts, note);
            // Outside connections: the main roads and railways the Roads and Rail Layers ended on the border.
            var connectionNotes = new List<string>();
            OutsideConnectionsPlan? connections = await layers.PlanAsync(Layer.OutsideConnections, entries => Task.FromResult(OutsideConnectionsLayer.Plan(request, roads, rail, entries, connectionNotes))).ConfigureAwait(false);
            foreach (string note in connectionNotes) layers.Note(Layer.OutsideConnections, note);

            // Road upgrades need the Roads Layer: bike lanes, street trees and medians on its pieces.
            var upgradeNotes = new List<string>();
            RoadUpgradesPlan? upgrades = await layers.PlanAsync(Layer.RoadUpgrades, entries => RoadUpgradesLayer.PlanAsync(request, context, progress, roads, entries, upgradeNotes, streetTrees, token)).ConfigureAwait(false);
            foreach (string note in upgradeNotes) layers.Note(Layer.RoadUpgrades, note);

            // Ground paint: land cover and land use, nothing on water; fields cut along the planned roads, paths and rail, slopes from the terrain.
            // Share the same observations even if a provider fails. Load inside a Layer boundary.
            ClimatePlan? rain = await climatePlan.ConfigureAwait(false);
            var biome = new Lazy<Task<Trees.Biome>>(() => Trees.Biome.ReadAsync(request, context, source, progress, rain, token));
            var groundNotes = new List<string>();
            GroundPlan? ground = await layers.PlanAsync(Layer.Ground, entries => GroundLayer.PlanAsync(request, context, source, progress, entries, token, waterPlan, groundNotes, terrain,
                (roads?.Submissions ?? Enumerable.Empty<RoadSubmission>()).Concat(paths?.Network.Submissions ?? Enumerable.Empty<RoadSubmission>()).Concat(rail?.Tracks.Submissions ?? Enumerable.Empty<RoadSubmission>()), biome.Value)).ConfigureAwait(false);
            foreach (string note in groundNotes) layers.Note(Layer.Ground, note);

            // Do not replace the foreground Layer's progress with background retry messages.
            while (progress != null && !fenceData.IsCompleted)
            {
                token.ThrowIfCancellationRequested();
                TimeSpan elapsed = fenceClock.Elapsed;
                progress.Report(elapsed < TimeSpan.FromSeconds(10) ? "Downloading mapped fences, hedges and built-up blocks"
                    : FormattableString.Invariant($@"Fences: still trying ({elapsed:mm\:ss} of {FencesLayer.DownloadLimit:mm\:ss})"));
                await Task.WhenAny(fenceData, Task.Delay(1000, token)).ConfigureAwait(false);
            }
            var downloaded = await fenceData.ConfigureAwait(false);
            RoadsPlan? fences = downloaded == null ? null : await layers.PlanAsync(Layer.Fences, entries =>
                Task.FromResult(FencesLayer.Plan(request, downloaded, waterPlan, roads, paths, rail, entries, fenceNotes, token))).ConfigureAwait(false);
            foreach (string note in fenceNotes) layers.Note(Layer.Fences, note);

            // Trees keep clear of everything planned before them: water and road corridors; path and
            // rail corridors are added here with one NetworkCorridors call each as those Layers come.
            // A Roads Layer that is unchecked or failed has no plan, so trees ignore roads. The list
            // is built inside the Trees Layer boundary: a failure there skips the trees, not the Import.
            var treeNotes = new List<string>();
            TreesPlan? trees = await layers.PlanAsync(Layer.Trees, entries =>
            {
                var keepClear = new List<Trees.KeepClear>();
                if (fences != null)
                {
                    double Width(RoadSubmission s) => 2 * (s.PrefabId == request.FencePrefab?.PrefabId
                        ? request.FencePrefab.HalfWidth : request.HedgePrefab?.HalfWidth ?? 0);
                    keepClear.Add(Trees.NetworkCorridors.Curves("fences and hedges", fences.Submissions.Select(s =>
                        (s.Start, s.Control1, s.Control2, s.End, Width(s)))));
                }
                if (waterPlan != null) keepClear.Add(Trees.KeepClear.Water(waterPlan));
                if (roads != null && request.RoadCatalogue != null) keepClear.Add(Trees.NetworkCorridors.Roads(roads, request.RoadCatalogue));
                // Roads with street trees: the crowns of those trees, so the same tree cover is not planted twice.
                if (upgrades != null && request.RoadCatalogue != null)
                    keepClear.Add(RoadUpgradesLayer.StreetTreeCorridors(upgrades, request.RoadCatalogue));
                if (rail != null && request.RoadCatalogue != null)
                {
                    var widths = request.RoadCatalogue.Tracks.ToDictionary(t => t.PrefabId, t => t.WidthMeters, StringComparer.Ordinal);
                    keepClear.Add(Trees.NetworkCorridors.Curves("rail", rail.Tracks.Submissions.Select(s => (s.Start, s.Control1, s.Control2, s.End, widths.TryGetValue(s.PrefabId, out double w) ? w : 12d))));
                }
                if (paths != null && request.RoadCatalogue != null)
                    keepClear.Add(Trees.NetworkCorridors.Curves("paths", paths.Network.Submissions.Select(s => (s.Start, s.Control1, s.Control2, s.End, PathsLayer.WidthOf(s, request.RoadCatalogue)))));
                // The roundabouts' rings, which no road piece runs along any more.
                if (roundabouts != null && roundabouts.Roundabouts.Count > 0)
                    keepClear.Add(Trees.KeepClear.Corridors("roundabouts", roundabouts.Roundabouts.Select(r =>
                        ((IReadOnlyList<Cs2HorizontalCoordinate>)new[] { new Cs2HorizontalCoordinate(r.Position.X, r.Position.Z), new Cs2HorizontalCoordinate(r.Position.X, r.Position.Z) },
                            r.RadiusMetres + 8d))));
                return TreesLayer.PlanAsync(request, context, source, progress, entries, keepClear, token, terrain, treeNotes, biome.Value, streetTrees);
            }).ConfigureAwait(false);
            foreach (string note in treeNotes) layers.Note(Layer.Trees, note);

            // Natural resources use the ground's cropland and the trees' forest.
            var resourceNotes = new List<string>();
            NaturalResourcesPlan? resources = await layers.PlanAsync(Layer.NaturalResources, entries => NaturalResourcesLayer.PlanAsync(request, context, source, progress, entries, token, waterPlan, ground, trees, resourceNotes)).ConfigureAwait(false);
            foreach (string note in resourceNotes) layers.Note(Layer.NaturalResources, note);

            ClimatePlan? climate = await climatePlan.ConfigureAwait(false);
            foreach (string note in climateNotes) layers.Note(Layer.Climate, note);

            // Ticket-122: the channels the roads narrowed, on the water's own report entries.
            layers.Amend(Layer.Water, entries => ChannelGiveWay.Report(waterPlan, entries));
            token.ThrowIfCancellationRequested();
            request.Log?.Invoke("plan ready after " + Seconds(planClock.Elapsed));
            progress?.Report("Plan ready");
            if (roads != null) roads.LeftHandTraffic = request.LeftHandTraffic;
            return new ImportResult(new ImportPlan(terrain, waterPlan)
            {
                Climate = climate,
                Roads = roads, Paths = paths, Fences = fences, RoadNames = names, TrafficControl = traffic, CulDeSacs = culDeSacs, Roundabouts = roundabouts, Trees = trees, Ground = ground, Rail = rail, NaturalResources = resources, OutsideConnections = connections, RoadUpgrades = upgrades, GoToTargets = GoToTargets.Plan(request, waterPlan)
            }, layers.Report()) { Timing = timing.Snapshot() };
        }

        private static string Seconds(TimeSpan t) => t.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";

        /// <summary>The task, with a timing line in the log when it ends.</summary>
        private static Task<T> Timed<T>(ImportRequest request, string what, Task<T> task, Func<T, string> describe)
        {
            if (request.Log == null) return task;
            var timer = Stopwatch.StartNew();
            return task.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion) request.Log?.Invoke(what + ": " + Seconds(timer.Elapsed) + " (" + describe(t.Result) + ")");
                return t;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
        }

        /// <summary>
        /// Runs each step of a Layer's planning inside the Layer boundary: a step of an unchecked
        /// Layer is not run, and an exception other than a cancel is reported against its Layer,
        /// which then plans nothing more, while the other Layers carry on. A cancel of the Import
        /// always propagates; any other cancellation (a provider's own timeout) fails only its Layer.
        /// </summary>
        private sealed class LayerBoundary
        {
            private readonly ImportRequest _request;
            private readonly CancellationToken _token;
            private readonly ImportPlanningTiming.Recorder _timing;
            private readonly Dictionary<Layer, List<ReportEntry>> _entries = new Dictionary<Layer, List<ReportEntry>>();
            private readonly HashSet<Layer> _failed = new HashSet<Layer>();

            public LayerBoundary(ImportRequest request, CancellationToken token, ImportPlanningTiming.Recorder timing)
            {
                _request = request;
                _token = token;
                _timing = timing;
                foreach (Layer layer in request.Layers) _entries[layer] = new List<ReportEntry>();
            }

            /// <param name="what">The step, for the timing line in the log.</param>
            public async Task<T?> PlanAsync<T>(Layer layer, Func<List<ReportEntry>, Task<T?>> step, string what = "plan") where T : class
            {
                // (The water and terrain are planned on another thread while the roads are: ticket #89.)
                lock (_failed) if (!_request.Includes(layer) || _failed.Contains(layer)) return null;
                _token.ThrowIfCancellationRequested();
                List<ReportEntry> entries = _entries[layer];
                var timer = Stopwatch.StartNew();
                try
                {
                    T? result = await step(entries).ConfigureAwait(false);
                    _request.Log?.Invoke(what + " " + layer + ": " + Seconds(timer.Elapsed) + (result == null ? ", nothing planned" : string.Empty));
                    return result;
                }
                catch (OperationCanceledException) when (_token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lock (_failed) _failed.Add(layer);
                    _request.Log?.Invoke(what + " " + layer + ": failed after " + Seconds(timer.Elapsed) + ": " + ex.Message);
                    entries.Add(new ReportEntry(Outcome.Skipped, layer.ToString(), "could not be planned: " + ex.Message));
                    return null;
                }
                finally
                {
                    if (what == "plan") _timing.Planned(layer, timer.Elapsed);
                }
            }

            /// <summary>Changes a Layer's report entries after a later Layer's planning (nothing for an unchecked Layer).</summary>
            public void Amend(Layer layer, Action<List<ReportEntry>> change)
            {
                if (!_entries.TryGetValue(layer, out List<ReportEntry>? entries)) return;
                var timer = Stopwatch.StartNew();
                change(entries);
                _timing.Planned(layer, timer.Elapsed);
            }

            private readonly Dictionary<Layer, List<string>> _notes = new Dictionary<Layer, List<string>>();

            /// <summary>A whole-Layer fact for the report, such as where the roads came from.</summary>
            public void Note(Layer layer, string note)
            {
                if (string.IsNullOrWhiteSpace(note)) return;
                if (!_notes.TryGetValue(layer, out List<string>? list)) _notes[layer] = list = new List<string>();
                list.Add(note);
            }

            public ImportReport Report() =>
                new ImportReport(_request.Layers.Select(layer => new LayerReport(layer, _entries[layer], _notes.TryGetValue(layer, out List<string>? notes) ? notes : null)));
        }
    }
}
