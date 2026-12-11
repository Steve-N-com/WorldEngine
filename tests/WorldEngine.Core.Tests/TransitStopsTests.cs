using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Providers.Networking;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Import;
using WorldEngine.Core.Geometry;

namespace WorldEngine.Core.Tests
{
    internal static class TransitStopsTests
    {
        public static async Task<int> Run()
        {
            await ImportDoesNotPlanTransitStops();
            await MatchesImportedTransitSurfaces();
            Console.WriteLine("Transit stops tests: PASS (12 checks)");
            return 12;
        }

        private static async Task ImportDoesNotPlanTransitStops()
        {
            var source = new StopData();
            var request = new ImportRequest(0, 0, new[] { Layer.TransitStops }, 1000);
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            Check(result.Plan.TransitStops == null && source.QueryCount == 0
                && result.Report.Layers.All(layer => layer.Layer != Layer.TransitStops),
                "an Import ignores a legacy request for Transit stops");
        }

        private static async Task MatchesImportedTransitSurfaces()
        {
            var source = new StopData();
            var request = new ImportRequest(0, 0, new[] { Layer.Roads, Layer.Rail }, 1000);
            var context = MapCoordinateContext.CreateSquare(request.Centre, request.RealWorldWidthMetres);
            var entries = new List<ReportEntry>();
            TransitStopsPlan plan = await TransitStopsLayer.PlanAsync(request, context, source, entries, new List<string>(), CancellationToken.None);
            var roadsAndTracks = new[]
            {
                new TransitStopSurface(10, 1, 0, TransitMode.Bus, new[] { new RoadPoint(-70, -5), new RoadPoint(70, -5) }),
                new TransitStopSurface(11, 1, 1, TransitMode.Bus, new[] { new RoadPoint(-70, 5), new RoadPoint(70, 5) }),
                new TransitStopSurface(12, 2, 0, TransitMode.Tram, new[] { new RoadPoint(-70, 20), new RoadPoint(70, 20) }),
            };
            TransitStopMatch[] matches = plan.Match(roadsAndTracks, TransitMode.Bus | TransitMode.Tram).ToArray();
            var bus = matches.Single(m => m.Feature == "osm:node:1");
            Check(bus.SurfaceId == 11 && Math.Abs(bus.CurvePosition - 0.5) < 0.001, "a bus stop matches its own curb and keeps its position along the road");
            Check(matches.Single(m => m.Feature == "osm:way:2").SurfaceId == 12, "a mapped tram platform matches a tram track over a closer bus-only street");
            Check(matches.Single(m => m.Feature == "osm:node:3").Reason.Contains("built road"), "a bus pole far from built roads is skipped");
            Check(matches.Single(m => m.Feature == "osm:node:4").Reason.Contains("ambiguous"), "an on-road stop position between two curbs does not invent a direction");
            Check(entries.Any(e => e.Feature == "osm:node:5" && e.Outcome == Outcome.Skipped && e.Reason.Contains("station")),
                "a station has an explicit skip before in-game placement");
            Check(entries.Any(e => e.Feature == "osm:node:6" && e.Outcome == Outcome.Skipped && e.Reason.Contains("outside the playable map")),
                "a downloaded source outside the playable square is accounted for");
            Check(!matches.Any(m => m.Feature == "osm:node:5" || m.Feature == "osm:node:6"),
                "stations and sources outside the playable map never go to in-game placement");
            var competingCarriers = roadsAndTracks.Append(
                new TransitStopSurface(13, 3, 0, TransitMode.Bus, new[] { new RoadPoint(15, 0), new RoadPoint(45, 0) })).ToArray();
            Check(plan.Match(competingCarriers, TransitMode.Bus).Single(m => m.Feature == "osm:node:7").Reason.Contains("ambiguous"),
                "a stop between plausible curbs on different roads is skipped even if one is slightly closer");
            Check(plan.Match(roadsAndTracks, TransitMode.Bus).Single(m => m.Feature == "osm:way:2").Reason.Contains("prefab"), "a missing compatible prefab is reported");
            Check(source.QueryCount == 1, "the transit planner makes one separate source request for this area");

            var withoutNetwork = new ImportRequest(0, 0, Array.Empty<Layer>(), 1000);
            TransitStopsPlan absent = await TransitStopsLayer.PlanAsync(withoutNetwork, context, source, new List<ReportEntry>(), new List<string>(), CancellationToken.None);
            Check(absent.Match(roadsAndTracks, TransitMode.Bus | TransitMode.Tram).Single(m => m.Feature == "osm:node:1").Reason.Contains("layer is off"), "stops are skipped if their network layer is off, even in a world with nearby existing roads");
        }

        private sealed class StopData : ISourceData
        {
            public int QueryCount { get; private set; }

            public Task<SourceResponse> FetchAsync(DownloadRequestSpec request, CancellationToken token)
            {
                Check(request.Identity.Provider.DatasetId.Value == "osm-transit-stops", "the transit layer has its own cache identity");
                QueryCount++;
                const string xml = @"<osm>
                    <node id='1' lat='0.000052' lon='0'><tag k='highway' v='bus_stop' /></node>
                    <way id='2'><center lat='0.000081' lon='0'/><tag k='public_transport' v='platform'/><tag k='tram' v='yes'/></way>
                    <node id='3' lat='0.001' lon='0'><tag k='highway' v='bus_stop' /></node>
                    <node id='4' lat='0' lon='0.0003'><tag k='public_transport' v='stop_position'/><tag k='bus' v='yes'/></node>
                    <node id='5' lat='0.000052' lon='0.0005'><tag k='amenity' v='bus_station'/></node>
                    <node id='6' lat='0.0046' lon='0'><tag k='highway' v='bus_stop'/></node>
                    <node id='7' lat='0.000028' lon='0.00027'><tag k='highway' v='bus_stop'/></node>
                    </osm>";
                return Task.FromResult(SourceResponse.Content(() => new MemoryStream(Encoding.UTF8.GetBytes(xml))));
            }
        }

        private static void Check(bool yes, string message)
        {
            if (!yes) throw new Exception("Transit stops: " + message);
        }
    }
}
