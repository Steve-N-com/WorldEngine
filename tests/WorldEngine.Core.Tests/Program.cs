using System;
using System.Linq;
using System.Threading.Tasks;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// Runs every Core test suite. Each suite throws (or returns non-zero for the provider suite)
    /// on its first failure. Exit code 0 means every check passed. At the end the runner lists the
    /// place-level suites that ran and those skipped for a missing recording; with
    /// WORLDENGINE_REQUIRE_RECORDINGS=1 a skipped suite makes the run fail.
    /// </summary>
    internal static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            if (args.Length >= 2 && (args[0] == "biomes" || args[0] == "record-biomes" || args[0] == "biome-imports")) return await BiomeSweep.Run(args);
            if (args.Length == 1 && (args[0] == "transit-stops" || args[0] == "transit")) { await TransitStopsTests.Run(); return 0; }
            if (args.Length == 2 && args[0] == "record")
                return await TestPlaces.Record(args[1]);
            if (args.Length == 3 && args[0] == "record" && args[2] == "bathymetry")
                return await SurroundingsBathymetryTests.Record(args[1]);
            if (args.Length == 3 && args[0] == "record" && args[2] == "climate")
                return await TestPlaces.Record(args[1], climateOnly: true);
            if (args.Length == 3 && args[0] == "record" && args[2] == "canopy")
                return await RealismCommand.RecordCanopy(args[1]);
            if (args.Length == 3 && args[0] == "record" && args[2] == "surface-water")
                return await RealismCommand.RecordSurfaceWater(args[1]);
            if (args.Length >= 1 && args[0] == "national-lidar")
            {
                try
                {
                    if (args.Length == 3 && args[1] == "record") return await NationalLidarTests.Record(args[2]);
                    if (args.Length != 1)
                    {
                        Console.Error.WriteLine("Usage: national-lidar [record <place>]");
                        return 2;
                    }
                    await NationalLidarTests.Run();
                    return PlaceSuites.Report() ? 0 : 1;
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }

            if (args.Length == 1 && args[0] == "climate")
            {
                await ClimateTests.Run();
                return PlaceSuites.Report() ? 0 : 1;
            }
            if (args.Length > 0 && args[0] == "road-builder")
                return await RoadBuilderRecipeTests.RunCommand(args.Skip(1).ToArray());
            if (args.Length > 0 && args[0] == "contacts")
                return await SurfaceContactsReplay.Run(args.Skip(1).ToArray());
            if (args.Length > 0 && args[0] == "census-summary")
            {
                if (args.Length == 2) return CensusSummary.Run(args[1]);
                Console.Error.WriteLine("Usage: census-summary <tsv>");
                return 1;
            }

            if (args.Length == 1 && args[0] == "asymmetric-streets")
            {
                await AsymmetricStreetsTests.Run();
                return PlaceSuites.Report() ? 0 : 1;
            }
            if (args.Length == 1 && args[0] == "street-lane-fill")
            {
                await StreetLaneFillTests.Run();
                return PlaceSuites.Report() ? 0 : 1;
            }
            int checks = 0;
            if (args.Length == 2 && args[0] == "honolulu-diagnose")
                // Diagnostic: H-1 and Pali Highway in the Honolulu recording at a smoothing (Off, Light, Strong).
                return await CuttingsTests.Diagnose(args[1]);
            if (args.Length == 1 && args[0] == "cuttings")
            {
                // Only the cuttings suite (Honolulu's H-1).
                try { await CuttingsTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core cuttings tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "road-names")
            {
                // Only the road names suite.
                try { await RoadNamesTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core road names tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "paths")
            {
                // Only the paths suite (ticket #54).
                try { await PathsTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core paths tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "ground-roads")
            {
                // Only the ground roads suite (ticket #75).
                try { await GroundRoadsTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core ground roads tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "roundabouts")
            {
                try { await RoundaboutsTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core roundabout tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "roads")
                return await RunRoads();
            if (args.Length == 1 && args[0] == "honolulu-junctions")
            {
                try { await HonoluluJunctionTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "divided")
            {
                // Only the divided roads suite (ticket #119).
                try { await DividedRoadsTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core divided roads tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "bridges")
            {
                // Only the bridges suite, for quick runs while working on bridges.
                try { BridgeProfileTests.Run(); await BridgesTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core bridges tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "water-spread")
            {
                // The water spreading model and the terrain and stream rules for dry roads.
                try { WaterSpreadTests.Run(); RoadWaterClearanceTests.Run(); FinalRoadWaterTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core water spread tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "water-crossings")
            {
                // Only the unmapped water crossings suite (ticket #99).
                try { await WaterCrossingsTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core water crossings tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 4 && args[0] == "water-crossing-near")
                // Diagnostic (ticket #99): Mount Horeb's roads and water around a point, without and with the short bridges.
                return await WaterCrossingsTests.Near(double.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture), double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture), double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture));
            if (args.Length >= 1 && args[0] == "water-crossing-counts")
                // Diagnostic (ticket #99): roads with a gap over water, before and after, per recorded place.
                return await WaterCrossingsTests.Places(args.Skip(1).ToArray());
            if (args.Length == 2 && args[0] == "interchanges")
            {
                try { await InterchangesTests.CheckClearance(args[1]); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "interchanges")
            {
                // Only the interchanges suite (ticket #78).
                try { await InterchangesTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core interchanges tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "raised-merge")
            {
                // Only the raised-carriageway merge suite (ticket #90).
                try { await RaisedMergeTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core raised merge tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "highways")
            {
                try { await HighwaysTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length >= 2 && args[0] == "raised-pairs")
            {
                // Diagnostic (ticket #90): raised carriageways merged and still overlapping in a recorded place.
                return await RaisedMergeDiagnostics.Run(args[1], args.Length >= 4 ? double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : (double?)null,
                    args.Length >= 4 ? double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : (double?)null);
            }
            if (args.Length == 1 && args[0] == "drivability-checks")
            {
                try { Console.WriteLine("drivability and road profile checks: " + (DrivabilityTests.Run() + RoadBumpsTests.Run())); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core drivability checks: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "short-dead-ends")
            {
                try { await ShortDeadEndsTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length >= 1 && args[0] == "drivability")
                // Diagnostic (ticket-118): the final road plan against the OSM road graph, per recorded place.
                return await DrivabilityTests.Places(args.Skip(1).ToArray());
            if (args.Length >= 1 && args[0] == "shape-vs-game")
                return await ShapeVsGame.Run(args.Skip(1).ToArray());
            if (args.Length == 1 && args[0] == "placement-checks")
            {
                try { BuiltRoadComparisonTests.Run(); await BridgesTests.McCullyApproachStaysOnTheGround(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 3 && args[0] == "shape-replay")
                // Diagnostic (ticket-125): Honolulu at 14336 m from a download cache, GameShape folds by class.
                return await DrivabilityTests.ShapeReplay(args[1], args[2]);
            if (args.Length >= 3 && args[0] == "water-roads")
                // Diagnostic (ticket-116): Honolulu at 14336 m from a download cache, ground roads in planned water.
                return await WaterRoadsDiagnostics.Run(args[1], args[2], args.Length > 3 ? args[3] : null);
            if (args.Length == 4 && args[0] == "plan-cache")
                // Diagnostic: a place the game generated, planned again from the mod's download cache, with timing lines.
                return await PlanDump.RunCache(args[1], args[2], args[3]);
            if (args.Length == 3 && args[0] == "plan-dump")
                // Diagnostic: every road piece and report entry of a recorded place at Everything.
                return await PlanDump.Run(args[1], args[2]);
            if (args.Length == 1 && args[0] == "raised-twins")
            {
                try { await RaisedTwinsTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core raised twins tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "parallel-arms")
            {
                // Only the ticket-126 parallel-arm checks of the clean-up.
                try { await RoadsCleanupTests.ParallelArms(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core parallel-arms: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "start-tiles")
            {
                StartTilesTests.Run();
                return 0;
            }
            if (args.Length == 1 && args[0] == "roads-cleanup")
            {
                // Only the roads clean-up suite.
                try { await RoadsCleanupTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core roads clean-up tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "surface-streets")
            {
                try { await SurfaceStreetsTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "rail")
            {
                // Only the rail and tram suite.
                try { await RailTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core rail tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "road-retry")
            {
                try { RoadPlacementRetryTests.Run(); await RoadRetryTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "outside-connections")
            {
                // Only the outside connections suite.
                try { await OutsideConnectionsTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core outside connections tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "road-sources")
            {
                // Only the road source suite (Overpass, then map tiles).
                try { await RoadSourcesTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core road source tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length >= 2 && args.Length <= 4 && (args[0] == "time" || args[0] == "time-streets"))
            {
                double? limit = args.Length >= 3 ? double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : (double?)null;
                return await PlanFingerprint.Place(args[1], timing: true, timingLimit: limit,
                    expectedPath: args.Length == 4 ? args[3] : null, streets: args[0] == "time-streets");
            }
            if ((args.Length == 3 || (args.Length == 4 && args[3] == "--mapped-ground")) && args[0] == "ground-pictures")
                // Pictures of a recorded place's planned ground paint, its blockiness and the Ground step's time (ticket #97).
                return await GroundPictures.Run(args[1], args[2], previewMappedGroundPaint: args.Length == 4);
            if (args.Length == 1 && args[0] == "coastline")
            {
                // Only the coastline suite (ticket #109).
                try { await CoastlineTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core coastline tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if ((args.Length == 3 || args.Length == 5) && args[0] == "coast-pictures")
                // Pictures of a recorded place's planned coast against the mapped one (ticket #109); optionally centred on a latitude and longitude.
                return await CoastlineTests.Pictures(args[1], args[2], args.Length == 5 ? args[3] : null, args.Length == 5 ? args[4] : null);
            if (args.Length == 2 && args[0] == "realism")
                return await RealismCommand.Run(args[1]);
            if (args.Length == 1 && args[0] == "realism-tests")
            {
                try { Console.WriteLine("realism checks: " + await RealismTests.Run()); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length >= 2 && args.Length <= 3 && args[0] == "fingerprint")
                // A hash of each Layer's plan and report for a recorded place at "Everything" (ticket #89):
                // a change that only makes planning faster must not change any of them.
                return await PlanFingerprint.Place(args[1], expectedPath: args.Length == 3 ? args[2] : null);
            if (args.Length == 1 && args[0] == "downloads")
            {
                // Only the download budget and retry backoff suites (tickets #79, #113, #115): a fake network, no recordings.
                try { await DownloadBudgetTests.Run(); await RetryBackoffTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core download tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "winhttp")
            {
                // Only the Windows HTTP suite (ticket-114): header parsing, no network.
                try { await WindowsHttpTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core Windows HTTP tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length >= 1 && args[0] == "winhttp-live")
                // One real request to overpass-api.de through WinHTTP (needs the network): GET /api/status,
                // or with "post" a one-node query.
                return await WindowsHttpTests.Live(args.Length == 2 && args[1] == "post");
            if (args.Length == 1 && args[0] == "traffic-control")
            {
                // Only the traffic control suite.
                try { await TrafficControlTests.Run(); await CrosswalksTests.Run(); await TrafficLightAccuracyTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core traffic control tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "road-upgrades")
            {
                // Only the road upgrades suite.
                try { await RoadUpgradesTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core road upgrades tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "cul-de-sacs")
            {
                // Only the cul-de-sac suite.
                try { await CulDeSacsTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core cul-de-sac tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "roundabouts")
            {
                // Only the roundabout suite.
                try { await RoundaboutsTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core roundabout tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "scale")
            {
                // Only the scale suite (ticket 180).
                try { await ScaleTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core scale tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "fences")
                return await FencesTests.Run() > 0 ? 0 : 1;
            if (args.Length == 1 && args[0] == "panel")
            {
                // Only the panel model suite (ticket #91).
                try { PanelModelTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core panel model tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "time-estimate")
            {
                // Only the time estimate suite (ticket #93).
                try { TimeEstimateTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core time estimate tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "problem-report")
            {
                // Only the Report a problem suite (ticket #87).
                try { ProblemReportTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core problem report tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "go-to")
            {
                // Only the Go to box suite (ticket #96).
                try { GoToPlacesTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core go to places tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "report-summary")
            {
                // Only the report summary suite.
                try { ReportSummaryTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core report summary tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "tunnels")
            {
                // Only the tunnels suite, for quick runs while working on tunnels.
                try { await TunnelsTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core tunnels tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "water-check")
            {
                // Only the water check and go-to suites, for quick runs.
                try { WaterCoverageTests.Run(); await WaterCheckPlaceTests.Run(); await GoToTargetsTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core water check tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "inland-water")
            {
                // Only the inland water place suite (ticket #89).
                try { await InlandWaterPlaceTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core inland water tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "creeks")
            {
                // Only the creek suite (ticket #77).
                try { await CreekPlaceTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core creek tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "creek-banks")
            {
                // Only the creek banks suite (ticket-116, Honolulu).
                try { await CreekBanksPlaceTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core creek banks tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "trees")
            {
                // Only the trees suite, for quick runs while working on the Trees Layer.
                try { await TreesPlaceTests.Run(); await TreeSpeciesPlaceTests.Run(); await TreeClimatePlaceTests.Run(); await TreesAfterNetworksTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core trees tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if ((args.Length == 1 || args.Length == 2) && args[0] == "bathymetry")
            {
                try
                {
                    Console.WriteLine("Bathymetry checks: " + await SurroundingsBathymetryTests.Run(args.Length == 2 ? args[1] : null));
                    return PlaceSuites.Report() ? 0 : 1;
                }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core bathymetry: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "surroundings")
            {
                // Only the elevation source, surroundings and smoothing suites.
                try { Console.WriteLine("surroundings: " + (Checkpoint11CTerrainTests.Run() + await SurroundingsAndSmoothingTests.Run()) + " checks"); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core surroundings: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "terrain")
            {
                // Only the terrain sampling suite.
                try { Console.WriteLine("terrain: " + Checkpoint11ATerrainTests.Run() + " checks"); return 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core terrain: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "ground")
            {
                // Only the ground paint suite.
                try { await GroundPlaceTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core ground tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "live-shape")
            {
                try { PreviewShapeRepairTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "late")
            {
                // The suites at the end of the full run (road profiles on places, then the Layers planned on the roads), for a change that only they can catch.
                try
                {
                    await RoadBumpsTests.Places(); await RoadNamesTests.Run(); await TrafficControlTests.Run(); await CrosswalksTests.Run(); await TrafficLightAccuracyTests.Run();
                    await CulDeSacsTests.Run(); await RoundaboutsTests.Run(); await ScaleTests.Run(); await DetailLevelTests.Run(); await BestEffortImportTests.Run();
                    await RailTests.Run(); await PathsTests.Run(); await OutsideConnectionsTests.Run(); await RoadUpgradesTests.Run();
                    return PlaceSuites.Report() ? 0 : 1;
                }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core late suites: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "road-spread")
            {
                try { RoadSpreadTests.Run(); DoubledRoadsTests.Run(); NewPlantsTests.Run(); MappedTreesTests.Run(); ParkingLotsTests.Run(); return 0; }
                catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "shape-repair")
            {
                // Only the invalid-shape model and repair suite (ticket #93).
                try { ShapeRepairTests.Run(); DivergeStemsTests.Run(); await ShapeRepairTests.Places(); await DivergeStemsTests.Places(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core shape-repair: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 1 && args[0] == "fold-repair")
            {
                // Only the fold repair suite (ticket-125).
                try { FoldRepairTests.Run(); await FoldRepairTests.Places(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core fold-repair: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length == 2 && args[0] == "shape-model")
            {
                // Diagnostic: how many of a Monaco run's forced pieces the shape model predicts (ticket #81).
                try { return await ShapeModelTests.Monaco(args[1]); }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core shape-model: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length >= 1 && args[0] == "batches")
            {
                // Only the submission batch suite (ticket #82); "batches <place>" also simulates a recorded place's plan.
                try { SubmissionBatchesTests.Run(); RoadAlternativesTests.Run(); RoadPlacementRetryTests.Run(); RoadCensusTests.Run(); ErrorBlameTests.Run(); PreviewErrorsTests.Run(); ShortPiecesTests.Run(); PathJoinsTests.Run(); PathShoreTests.Run(); ToolOutputGuardTests.Run(); return args.Length == 2 ? await SubmissionBatchesTests.Place(args[1]) : 0; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core batches: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            if (args.Length >= 2 && args[0] == "forced-shape-replay")
                // Diagnostic (issue #78): recorded placement-flags folders through ForcedShapeMarks.
                return ForcedShapeReplay.Run(args.Skip(1));
            if (args.Length == 1 && args[0] == "resources")
            {
                // Only the natural resources suite.
                try { await NaturalResourcesPlaceTests.Run(); return PlaceSuites.Report() ? 0 : 1; }
                catch (Exception ex) { Console.Error.WriteLine("WorldEngine.Core resources tests: FAIL"); Console.Error.WriteLine(ex); return 1; }
            }
            try
            {
                checks += CoordinateTests.Run();
                if (await ProviderTests.Run() != 0) return 1;
                checks += Checkpoint11ATerrainTests.Run();
                checks += Checkpoint11BTerrainTests.Run();
                checks += Checkpoint11CTerrainTests.Run();
                checks += Checkpoint12ATransportTests.Run();
                checks += Checkpoint13ATopologyTests.Run();
                checks += Checkpoint13BGeometryTests.Run();
                checks += RoadRequirementTests.Run();
                checks += Checkpoint16ACanonicalHydrologyTests.Run();
                checks += Checkpoint18AVegetationRegionsCapabilitiesTests.Run();
                checks += await ImportPlannerTests.Run();
                checks += ReportSummaryTests.Run();
            checks += PanelModelTests.Run();
                checks += TimeEstimateTests.Run();
            checks += ProblemReportTests.Run();
                checks += HeightFitTests.Run();
                checks += await HeightFitPlaceTests.Run();
                checks += SeaShapingTests.Run();
                checks += await WaterPlaceTests.Run();
                checks += await CoastlineTests.Run();
                checks += await InlandWaterPlaceTests.Run();
                checks += WaterCoverageTests.Run();
                checks += await WaterCheckPlaceTests.Run();
                checks += await CreekPlaceTests.Run();
                checks += await CreekBanksPlaceTests.Run();
                checks += WaterSpreadTests.Run();
                checks += RoadWaterClearanceTests.Run();
                checks += FinalRoadWaterTests.Run();
                checks += await GoToTargetsTests.Run();
                checks += GoToPlacesTests.Run();
                checks += await TreesPlaceTests.Run();
                checks += await TreeSpeciesPlaceTests.Run();
                checks += await TreeClimatePlaceTests.Run();
                checks += await ClimateTests.Run();
                checks += await TreesAfterNetworksTests.Run();
                checks += await GroundPlaceTests.Run();
                checks += await NaturalResourcesPlaceTests.Run();
                checks += await PlaceSearchTests.Run();
                checks += RoadCatalogueTests.Run();
                checks += RoadBuilderRecipeTests.Run();
                checks += await RoadBuilderRecipeTests.Places();
                checks += await SurroundingsAndSmoothingTests.Run();
                checks += await SurroundingsBathymetryTests.Run();
                checks += await RoadsLayerTests.Run();
                checks += await AsymmetricStreetsTests.Run();
                checks += await StreetLaneFillTests.Run();
                checks += BridgeProfileTests.Run();
                checks += await BridgesTests.Run();
                checks += await HonoluluJunctionTests.Run();
                checks += await WaterCrossingsTests.Run();
                checks += await TunnelsTests.Run();
                checks += await InterchangesTests.Run();
                checks += await GroundRoadsTests.Run();
                checks += await CuttingsTests.Run();
                checks += await RoadsCleanupTests.Run();
                checks += await ShortDeadEndsTests.Run();
                checks += StartTilesTests.Run();
                checks += await RaisedTwinsTests.Run();
                checks += await RaisedMergeTests.Run();
                checks += await GradeSeparationTests.Run();
                checks += await RoadPiecesTests.Run();
                checks += await RoadRetryTests.Run();
                checks += await DividedRoadsTests.Run();
                checks += await HighwaysTests.Run();
                checks += await SurfaceStreetsTests.Run();
                checks += await ForcedPlacementTests.Run();
                checks += await ForceShapeTests.Run();
                checks += await ForceWaterTests.Run();
                checks += ShapeModelTests.Run();
                checks += BuiltRoadComparisonTests.Run();
                checks += ShapeRepairTests.Run();
                checks += DivergeStemsTests.Run();
                checks += RoadSpreadTests.Run();
                checks += DoubledRoadsTests.Run();
                checks += NewPlantsTests.Run();
                checks += BiomeTests.Run();
                checks += MappedTreesTests.Run();
                checks += await FencesTests.Run();
                checks += ParkingLotsTests.Run();
                checks += await ShapeRepairTests.Places();
                checks += await DivergeStemsTests.Places();
                checks += FoldRepairTests.Run();
                checks += RoadAlternativesTests.Run();
                checks += RoadPlacementRetryTests.Run();
                checks += RoadCensusTests.Run();
                checks += await FoldRepairTests.Places();
                checks += SubmissionBatchesTests.Run();
                checks += ErrorBlameTests.Run();
                checks += PreviewErrorsTests.Run();
                checks += ShortPiecesTests.Run();
                checks += PathJoinsTests.Run();
                checks += PathShoreTests.Run();
                checks += ToolOutputGuardTests.Run();
                checks += PreviewShapeRepairTests.Run();
                checks += await JunctionsTests.Run();
                checks += DrivabilityTests.Run();
                checks += await RealismTests.Run();
                checks += RoadBumpsTests.Run();
                checks += await RoadBumpsTests.Places();
                checks += await RoadNamesTests.Run();
                checks += await TrafficControlTests.Run();
                checks += await CrosswalksTests.Run();
                checks += await TrafficLightAccuracyTests.Run();
                checks += await CulDeSacsTests.Run();
                checks += await RoundaboutsTests.Run();
                checks += await ScaleTests.Run();
                checks += await DetailLevelTests.Run();
                checks += await NationalLidarTests.Run();
                checks += await BestEffortImportTests.Run();
                checks += await RoadSourcesTests.Run();
                checks += await DownloadBudgetTests.Run();
                checks += await OverpassServerTests.Run();
                checks += await RetryBackoffTests.Run();
                checks += await WindowsHttpTests.Run();
                checks += await RailTests.Run();
                checks += await TransitStopsTests.Run();
                checks += await PathsTests.Run();
                checks += await OutsideConnectionsTests.Run();
                checks += await RoadUpgradesTests.Run();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("WorldEngine.Core tests: FAIL");
                Console.Error.WriteLine(ex);
                return 1;
            }
            bool complete = PlaceSuites.Report();
            Console.WriteLine("WorldEngine.Core tests: " + (complete ? "PASS" : "FAIL") + " (" + checks + " checks plus the provider suite)");
            return complete ? 0 : 1;
        }

        // "roads": only the road suites, for quick runs while working on the Roads Layer.
        private static async Task<int> RunRoads()
        {
            try
            {
                int checks = await JunctionsTests.Run() + await RoadPiecesTests.Run() + await RoadRetryTests.Run() + await RoadsLayerTests.Run() + await BridgesTests.Run() + await TunnelsTests.Run() + await GroundRoadsTests.Run() + await RoadsCleanupTests.Run() + await GradeSeparationTests.Run() + await DividedRoadsTests.Run() + await ForcedPlacementTests.Run() + await ForceShapeTests.Run() + await ForceWaterTests.Run();
                bool complete = PlaceSuites.Report();
                Console.WriteLine("WorldEngine.Core road tests: " + (complete ? "PASS" : "FAIL") + " (" + checks + " checks)");
                return complete ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("WorldEngine.Core road tests: FAIL");
                Console.Error.WriteLine(ex);
                return 1;
            }
        }
    }
}
