using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;
using WorldEngine.Core.Trees;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The Trees Layer through the plan seam, on recorded places: trees stand in the real tree
    /// cover and in parks and orchards, never on water, within the density cap, the same for the
    /// same request; a failed cover download is reported and costs no other Layer.
    /// </summary>
    internal static class TreesPlaceTests
    {
        public static async Task<int> Run()
        {
            int checks = 0;
            checks += await InnsbruckForestsGetTreesAndWaterGetsNone();
            checks += await TheCapHoldsAtEveryDensity();
            checks += ThinningIsEvenAcrossTheMap();
            checks += ParkLawnsKeepTheirTreesAHectareAtEveryDensity();
            checks += await TheSameRequestGivesTheSameTrees();
            checks += await DavisParksAndOrchardsGetTrees();
            checks += await MappedTreesNeedNoLandCover();
            checks += await PartialStreetTreesAreNotPlanted();
            checks += await MappedTreesStayOffBuildings();
            checks += await DavisGetsMappedTrees();
            checks += await AFailedCoverDownloadLeavesTheOtherLayersIntact();
            checks += AKeepClearAreaRemovesTheTreesInside();
            Console.WriteLine("Trees place tests: PASS (" + checks + " checks)");
            return checks;
        }

        private static async Task<int> MappedTreesNeedNoLandCover()
        {
            TestPlace place = TestPlaces.Davis;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Trees }, 512);
            ImportResult result = await ImportPlanner.PlanAsync(request, new MappedTreeSource(), null, CancellationToken.None);
            TreesPlan? trees = result.Plan.Trees;
            Check(trees != null && trees.Count == 4 && Enumerable.Range(0, trees.Count).All(i => trees.Origin(i) == TreeOrigin.Mapped),
                "one mapped single tree and a three-tree row appear without land cover: " + Reasons(result));
            Check(trees!.MappedSourceId(0) == "osm:node:1" && Math.Abs(trees.X(0)) < 0.01 && Math.Abs(trees.Z(0)) < 0.01,
                "the single tree is planted at its source point");
            Check(Enumerable.Range(1, 3).All(i => trees.MappedSourceId(i) == "osm:way:1" && Math.Abs(trees.Z(i) - 11.1f) < 0.1f)
                && Enumerable.Range(2, 2).All(i => Math.Abs(trees.X(i) - trees.X(i - 1) - 8.7f) < 0.2f),
                "the row follows its source line with roughly eight metres between trees");
            Check(trees.MappedGenus(1) == TreeGenus.Pine, "the mapped row keeps its source genus");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Trees);
            ReportEntry single = report.Entries.Single(e => e.Feature == "osm:node:1");
            Check(single.Outcome == Outcome.Built && single.Count == 1, "one mapped tree is counted as one built source feature");
            ReportEntry row = report.Entries.Single(e => e.Feature == "osm:way:1");
            Check(row.Outcome == Outcome.Approximated && row.Count == 1 && row.Reason.Contains("3 trees"),
                "a row is one approximated source feature with the number of generated trees in its reason");
            Check(report.Notes.Any(note => note.Contains("building footprints could not be checked")),
                "mapped trees report when footprint coverage is unavailable");
            return 7;
        }

        private static async Task<int> PartialStreetTreesAreNotPlanted()
        {
            TestPlace place = TestPlaces.Davis;
            var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Trees }, 512);
            var source = new MappedTreeSource(xml: @"<osm>
<node id=""1"" lat=""38.5449"" lon=""-121.7405""><tag k=""natural"" v=""tree""/></node>
<remark>runtime error: query timed out</remark>
</osm>");
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            Check(result.Plan.Trees == null && result.Report.Layers.Single(l => l.Layer == Layer.Trees).Entries.Any(
                e => e.Feature == "Mapped trees" && e.Outcome == Outcome.Skipped && e.Reason.Contains("incomplete")),
                "an Overpass remark makes the whole mapped-tree response unusable");
            return 1;
        }

        private static async Task<int> MappedTreesStayOffBuildings()
        {
            const double lat = 0.032958982557301, lon = 0.032958984375;
            var request = new ImportRequest(lat, lon, new[] { Layer.Trees }, 256);
            var source = new MappedTreeSource(new BuildingTileSource(), @"<osm>
<node id=""1"" lat=""0.032958982557301"" lon=""0.032958984375""><tag k=""natural"" v=""tree""/></node>
<node id=""2"" lat=""0.032958982557301"" lon=""0.03311170""><tag k=""natural"" v=""tree""/></node>
<node id=""3"" lat=""0.032958982557301"" lon=""0.03280627""/>
<way id=""1""><nd ref=""3""/><nd ref=""2""/><tag k=""natural"" v=""tree_row""/></way>
</osm>");
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            TreesPlan trees = result.Plan.Trees ?? throw new Exception("The open spots should still be planted");
            Check(trees.Count == 3 && trees.MappedSourceId(0) == "osm:node:2"
                && Enumerable.Range(1, 2).All(i => trees.MappedSourceId(i) == "osm:way:1" && Math.Abs(trees.X(i)) > 12),
                "the tree inside the building and the row's two interior spots are removed while the adjacent trees stay");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Trees);
            Check(report.Entries.Any(e => e.Feature == "osm:node:1" && e.Outcome == Outcome.Skipped && e.Reason == "kept clear of buildings"),
                "the tree inside the footprint is accounted for");
            ReportEntry row = report.Entries.Single(e => e.Feature == "osm:way:1");
            Check(row.Outcome == Outcome.Approximated && row.Count == 1 && row.Reason.Contains("2 trees")
                && row.Reason.Contains("kept clear of buildings"), "the partially planted row is accounted for once");
            return 3;
        }

        private sealed class BuildingTileSource : ISourceData
        {
            // One z14 building polygon, a 40 x 40 tile-unit square around the map centre.
            private static readonly byte[] Tile = Convert.FromHexString("1a240a086275696c64696e67121308011803220d09d81fd81f1a500000504f000f2880207802");

            public Task<SourceResponse> FetchAsync(Providers.Networking.DownloadRequestSpec request, CancellationToken token) =>
                Task.FromResult(request.Identity.Provider.ProviderId.Value == "openfreemap"
                    && request.Identity.StableResourceIdentity == "planet/14/8193/8190"
                    ? SourceResponse.Content(() => new MemoryStream(Tile))
                    : SourceResponse.Failed(null, "unavailable in this fixture"));
        }

        private sealed class MappedTreeSource : ISourceData
        {
            private readonly ISourceData? _other;
            private readonly string _xml;

            public MappedTreeSource(ISourceData? other = null, string? xml = null)
            {
                _other = other;
                _xml = xml ?? @"<osm>
<node id=""1"" lat=""38.5449"" lon=""-121.7405""><tag k=""natural"" v=""tree""/></node>
<node id=""2"" lat=""38.5450"" lon=""-121.7405""/><node id=""3"" lat=""38.5450"" lon=""-121.7402""/>
<way id=""1""><nd ref=""2""/><nd ref=""3""/><tag k=""natural"" v=""tree_row""/><tag k=""genus"" v=""Pinus""/></way>
</osm>";
            }

            public Task<SourceResponse> FetchAsync(Providers.Networking.DownloadRequestSpec request, CancellationToken token)
            {
                if (request.Identity.Provider.DatasetId.Value == "osm-street-trees")
                    return Task.FromResult(SourceResponse.Content(() => new MemoryStream(Encoding.UTF8.GetBytes(_xml))));
                return _other?.FetchAsync(request, token) ?? Task.FromResult(SourceResponse.Failed(null, "unavailable in this fixture"));
            }
        }

        private static async Task<int> DavisGetsMappedTrees()
        {
            TestPlace place = TestPlaces.Davis;
            if (TestPlaces.OpenRecording(place) == null) return 0;
            var source = new StreetTreeRecording(new RecordedSourceData(TestPlaces.RecordingFolder(place), allowSameArea: true));
            RoadCatalogue catalogue = RailTests.FixtureCatalogue();
            var request = new ImportRequest(place.Latitude, place.Longitude,
                new[] { Layer.Water, Layer.Roads, Layer.Rail, Layer.Trees }, place.MapSizeMetres)
            {
                RoadCatalogue = catalogue, TreeDensity = TreeDensity.Low, RoadRetryPause = TimeSpan.Zero
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            TreesPlan trees = result.Plan.Trees ?? throw new Exception("Davis has no tree plan: " + Reasons(result));
            int[] mapped = Enumerable.Range(0, trees.Count).Where(i => trees.Origin(i) == TreeOrigin.Mapped).ToArray();
            Check(mapped.Length >= 1000, "Davis plants its mapped trees as their own origin: " + mapped.Length + "; " + Reasons(result));
            var context = Context(place);
            var singles = (source.Answer ?? throw new Exception("No Davis OSM tree response")).Root!.Elements("node")
                .Where(n => n.Elements("tag").Any(t => (string?)t.Attribute("k") == "natural" && (string?)t.Attribute("v") == "tree"))
                .ToDictionary(n => "osm:node:" + (string?)n.Attribute("id"), n => context.RealToCS2(new Wgs84Coordinate(
                    (double)n.Attribute("lat")!, (double)n.Attribute("lon")!)), StringComparer.Ordinal);
            Check(mapped.Where(i => trees.MappedSourceId(i)!.StartsWith("osm:node:", StringComparison.Ordinal))
                .All(i => singles.TryGetValue(trees.MappedSourceId(i)!, out Cs2HorizontalCoordinate p)
                    && Math.Abs(trees.X(i) - p.X) < 0.01 && Math.Abs(trees.Z(i) - p.Z) < 0.01), "mapped single trees stay within 1 cm of their OSM points");

            RoadsPlan roads = result.Plan.Roads ?? throw new Exception("Davis has no road plan");
            WaterPlan water = result.Plan.Water ?? throw new Exception("Davis has no water plan");
            RailPlan rail = result.Plan.Rail ?? throw new Exception("Davis has no rail plan");
            KeepClear roadClear = NetworkCorridors.Roads(roads, catalogue);
            var widths = catalogue.Tracks.ToDictionary(t => t.PrefabId, t => t.WidthMeters, StringComparer.Ordinal);
            KeepClear railClear = NetworkCorridors.Curves("rail", rail.Tracks.Submissions.Select(s =>
                (s.Start, s.Control1, s.Control2, s.End, widths[s.PrefabId])));
            Check(rail.Tracks.Submissions.Count > 0 && mapped.All(i => !water.IsWaterAt(trees.X(i), trees.Z(i))
                && !roadClear.Contains(trees.X(i), trees.Z(i)) && !railClear.Contains(trees.X(i), trees.Z(i))),
                "mapped trees stay clear of planned roads, rail and water");
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Trees);
            var mappedOutcomes = report.Entries.Where(e => e.Feature.StartsWith("osm:", StringComparison.Ordinal))
                .ToDictionary(e => e.Feature, StringComparer.Ordinal);
            Check(mappedOutcomes.Count >= singles.Count && mappedOutcomes.Values.All(e => e.Count == 1)
                && mapped.All(i => mappedOutcomes[trees.MappedSourceId(i)!].Outcome ==
                    (trees.MappedSourceId(i)!.StartsWith("osm:node:", StringComparison.Ordinal) ? Outcome.Built : Outcome.Approximated))
                && mappedOutcomes.Values.Any(e => e.Outcome == Outcome.Skipped && e.Reason == "kept clear of roads"),
                "the Trees report counts each mapped source once and explains those kept clear of roads");
            Check(trees.Count <= TreeScatter.Cap(request.TreeDensity), "the combined Trees plan stays within the density cap");

            KeepClear nearMapped = KeepClear.Corridors("mapped trees", mapped.Select(i =>
            {
                var p = new Cs2HorizontalCoordinate(trees.X(i), trees.Z(i));
                return ((IReadOnlyList<Cs2HorizontalCoordinate>)new[] { p, p }, 2.99d);
            }));
            Check(Enumerable.Range(0, trees.Count).Where(i => trees.Origin(i) != TreeOrigin.Mapped)
                .All(i => !nearMapped.Contains(trees.X(i), trees.Z(i))), "scattered trees leave room for mapped trees");
            Check(report.Entries.Any(e => e.Feature == "Scattered trees near mapped trees" && e.Outcome == Outcome.Skipped),
                "the Trees report counts scattered spots removed around mapped trees");

            ImportResult replay = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            string fingerprint = PlanFingerprint.Of(trees);
            Check(fingerprint == PlanFingerprint.Of(replay.Plan.Trees)
                && PlanFingerprint.Of(report) == PlanFingerprint.Of(replay.Report.Layers.Single(l => l.Layer == Layer.Trees)),
                "the Davis recording produces the same trees and report on replay");
            int placedSingles = mapped.Count(i => trees.MappedSourceId(i)!.StartsWith("osm:node:", StringComparison.Ordinal));
            Console.WriteLine("  Davis mapped trees: " + mapped.Length + " planted (" + placedSingles + " singles, "
                + (mapped.Length - placedSingles) + " from rows); " + singles.Count + " source singles; fingerprint " + fingerprint);
            return 8;
        }

        private sealed class StreetTreeRecording : ISourceData
        {
            private readonly ISourceData _recorded;
            public StreetTreeRecording(ISourceData recorded) { _recorded = recorded; }
            public XDocument? Answer { get; private set; }

            public async Task<SourceResponse> FetchAsync(Providers.Networking.DownloadRequestSpec request, CancellationToken token)
            {
                SourceResponse response = await _recorded.FetchAsync(request, token);
                if (response.Succeeded && request.Identity.Provider.DatasetId.Value == "osm-street-trees")
                    using (Stream stream = response.OpenRead()) Answer = XDocument.Load(stream);
                return response;
            }
        }

        private static async Task<int> InnsbruckForestsGetTreesAndWaterGetsNone()
        {
            TestPlace place = TestPlaces.Innsbruck;
            ImportResult? result = await Plan(place, TreeDensity.Medium, Layer.Terrain, Layer.Water, Layer.Trees);
            if (result == null) return 0;
            TreesPlan trees = result.Plan.Trees ?? throw new Exception("Innsbruck has no tree plan: " + Reasons(result));
            WaterPlan water = result.Plan.Water ?? throw new Exception("Innsbruck has no water plan: " + Reasons(result));
            MapCoordinateContext context = Context(place);

            Check(trees.Count > 100000, "Innsbruck's wooded mountainsides yield many trees: " + trees.Count);
            int wet = 0;
            for (int i = 0; i < trees.Count; i++) if (water.IsWaterAt(trees.X(i), trees.Z(i))) wet++;
            Check(wet == 0, "no tree stands on the sea, a lake, a river or a canal: " + wet + " do");

            // The forest on the Paschberg south-east of the city is wooded; the old town only has the scattered garden and street
            // trees built-up land gets (15% of its spots since 2026-12-06, when a leafy town came out bare).
            int forest = Near(trees, context, 47.2470, 11.4220, 250);
            int oldTown = Near(trees, context, 47.2685, 11.3935, 250);
            Check(forest > 200, "the Paschberg forest has trees: " + forest);
            Check(oldTown < forest / 4, "the old town has few, as built-up land does: " + oldTown + " against " + forest + " in the forest");
            return 4;
        }

        private static async Task<int> TheCapHoldsAtEveryDensity()
        {
            int checks = 0;
            int previous = 0;
            foreach (TestPlace place in new[] { TestPlaces.Davis, TestPlaces.Innsbruck })
            foreach (TreeDensity density in new[] { TreeDensity.Low, TreeDensity.Medium, TreeDensity.High })
            {
                if (density == TreeDensity.Low) previous = 0;
                ISourceData? source = TestPlaces.OpenRecording(place);
                if (source == null) continue;
                bool testMappedPriority = place == TestPlaces.Innsbruck && density == TreeDensity.High;
                if (testMappedPriority)
                    source = new MappedTreeSource(source, @"<osm><node id=""1"" lat=""47.272"" lon=""11.393""><tag k=""natural"" v=""tree""/></node></osm>");
                var request = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Water, Layer.Trees }, place.MapSizeMetres) { TreeDensity = density };
                ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
                TreesPlan trees = result.Plan.Trees ?? throw new Exception("no tree plan: " + Reasons(result));
                int cap = Trees.TreeScatter.Cap(density);
                LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Trees);
                Check(trees.Count <= cap, density + ": " + trees.Count + " trees within the cap of " + cap);
                Check(trees.Count > previous, density + " places more trees than the density below: " + trees.Count + " against " + previous);
                int rowTrees = Enumerable.Range(0, trees.Count).Count(i => trees.MappedSourceId(i)?.StartsWith("osm:way:", StringComparison.Ordinal) == true);
                Check(report.Built == trees.Count - rowTrees, density + ": the report counts scattered and single trees as built; rows are approximated");
                ReportEntry? thinned = report.Entries.SingleOrDefault(e => e.Feature == "Trees over the density cap");
                if (trees.Count == cap)
                    Check(thinned != null && thinned.Outcome == Outcome.Skipped && thinned.Reason.Contains(cap.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)),
                        density + ": the thinned trees are reported with the cap: " + Reasons(result));
                Console.WriteLine("  " + place.Name + " trees at " + density + ": " + trees.Count + (thinned != null ? " (" + thinned.Count + " thinned)" : ""));
                // Decision of 2026-11-12: High allows 1.5 million trees at 6 m spacing. Innsbruck's forested mountains fill the cap.
                if (testMappedPriority)
                {
                    Check(trees.Count == cap, "Innsbruck reaches the High cap: " + trees.Count);
                    Check(Enumerable.Range(0, trees.Count).Any(i => trees.MappedSourceId(i) == "osm:node:1"),
                        "the mapped tree is kept when the scattered trees reach the cap");
                    checks += 2;
                }
                previous = trees.Count;
                checks += 3;
            }
            Check(Trees.TreeScatter.Cap(TreeDensity.Medium) == 500000, "the default density caps at 500 thousand trees");
            Check(Trees.TreeScatter.Cap(TreeDensity.High) == 1500000, "the High density caps at 1.5 million trees");
            return checks + 2;
        }

        private static int ParkLawnsKeepTheirTreesAHectareAtEveryDensity()
        {
            // A park everywhere: High's finer spacing must not turn the lawns into woods (Aldrich Park, Irvine, 2026-12-10).
            const double size = 2000;
            Func<double, double, TreeOrigin?> park = (x, z) => TreeOrigin.Park;
            var none = new Trees.KeepClear[0];
            double PerHectare(TreeDensity d) => Trees.TreeScatter.Scatter(size, Trees.TreeScatter.Spacing(d), int.MaxValue, park, none, false, CancellationToken.None).Trees.Count / (size * size / 10000d);
            double medium = PerHectare(TreeDensity.Medium), high = PerHectare(TreeDensity.High);
            Check(Math.Abs(medium - Trees.TreeScatter.ParkTreesPerHectare) < 1.5 && Math.Abs(high - Trees.TreeScatter.ParkTreesPerHectare) < 1.5,
                "park lawns get about " + Trees.TreeScatter.ParkTreesPerHectare.ToString("0.0") + " trees a hectare at Medium and High: " + medium.ToString("0.0") + " and " + high.ToString("0.0"));
            Check(Trees.TreeScatter.ParkShareAt(Trees.TreeScatter.Spacing(TreeDensity.Medium)) == Trees.TreeScatter.ParkShare
                && Trees.TreeScatter.ParkShareAt(Trees.TreeScatter.Spacing(TreeDensity.Low)) == Trees.TreeScatter.ParkShare, "Medium and Low keep the park share");
            Check(Trees.TreeScatter.ParkGroveKeep(Trees.TreeScatter.Spacing(TreeDensity.Medium)) == 1d && Trees.TreeScatter.ParkGroveKeep(Trees.TreeScatter.Spacing(TreeDensity.Low)) == 1d,
                "park groves are thinned only at High");
            double grove = Trees.TreeScatter.ParkGroveKeep(Trees.TreeScatter.Spacing(TreeDensity.High)) * Trees.TreeScatter.TreeCoverShare * 10000d / 36d;
            Check(Math.Abs(grove - Trees.TreeScatter.ParkGroveTreesPerHectare) < 0.01, "park groves at High keep " + grove.ToString("0") + " trees a hectare");
            return 4;
        }

        private static int ThinningIsEvenAcrossTheMap()
        {
            // Trees everywhere except a lake in the north-west quadrant: thinning to a third must
            // take the same share from every quadrant, not clear one part of the map.
            const double size = 4000;
            Func<double, double, TreeOrigin?> ground = (x, z) => x < -1000 && z > 1000 ? (TreeOrigin?)null : TreeOrigin.TreeCover;
            var none = new Trees.KeepClear[0];
            Trees.ScatterResult all = Trees.TreeScatter.Scatter(size, 10, int.MaxValue, ground, none, false, CancellationToken.None);
            int cap = all.Trees.Count / 3;
            Trees.ScatterResult thinned = Trees.TreeScatter.Scatter(size, 10, cap, ground, none, false, CancellationToken.None);
            Check(thinned.Trees.Count == cap && thinned.Thinned == all.Trees.Count - cap, "thinning keeps exactly the cap: " + thinned.Trees.Count + " of " + cap);
            int[] before = Quadrants(all.Trees), after = Quadrants(thinned.Trees);
            for (int q = 0; q < 4; q++)
            {
                double share = after[q] / (double)before[q];
                Check(Math.Abs(share - 1d / 3d) < 0.02, "quadrant " + q + " keeps a third of its trees: " + after[q] + " of " + before[q]);
            }
            // Finer: no 500 m block loses much more than the rest.
            Dictionary<(int, int), int> blocksBefore = Blocks(all.Trees), blocksAfter = Blocks(thinned.Trees);
            double worst = blocksBefore.Max(b => Math.Abs((blocksAfter.TryGetValue(b.Key, out int n) ? n : 0) / (double)b.Value - 1d / 3d));
            Check(worst < 0.08, "every 500 m block keeps about a third of its trees; worst off by " + worst.ToString("0.000"));
            return 6;
        }

        private static async Task<int> TheSameRequestGivesTheSameTrees()
        {
            ImportResult? first = await Plan(TestPlaces.Innsbruck, TreeDensity.High, Layer.Water, Layer.Trees);
            ImportResult? second = await Plan(TestPlaces.Innsbruck, TreeDensity.High, Layer.Water, Layer.Trees);
            if (first == null || second == null) return 0;
            TreesPlan a = first.Plan.Trees!, b = second.Plan.Trees!;
            bool same = a.Count == b.Count;
            for (int i = 0; same && i < a.Count; i++)
                same = a.X(i) == b.X(i) && a.Z(i) == b.Z(i) && a.Species(i, TreeSpeciesPlaceTests.InnsbruckSpecies) == b.Species(i, TreeSpeciesPlaceTests.InnsbruckSpecies) && a.RotationRadians(i) == b.RotationRadians(i) && a.Age(i) == b.Age(i);
            Check(same, "planning Innsbruck twice gives the same trees in the same order, with the same looks");
            return 1;
        }

        private static async Task<int> DavisParksAndOrchardsGetTrees()
        {
            TestPlace place = TestPlaces.Davis;
            ImportResult? result = await Plan(place, TreeDensity.Medium, Layer.Water, Layer.Trees);
            if (result == null) return 0;
            TreesPlan trees = result.Plan.Trees ?? throw new Exception("Davis has no tree plan: " + Reasons(result));
            LayerReport report = result.Report.Layers.Single(l => l.Layer == Layer.Trees);
            int parks = report.Entries.Where(e => e.Feature == "Trees in parks" && e.Outcome == Outcome.Built).Sum(e => e.Count);
            int orchards = report.Entries.Where(e => e.Feature == "Trees in orchards" && e.Outcome == Outcome.Built).Sum(e => e.Count);
            Check(parks > 500, "Davis's parks get trees: " + parks);
            Check(orchards > 5000, "the orchards around Davis get trees: " + orchards);
            Console.WriteLine("  Davis trees at Medium: " + trees.Count + " (" + parks + " in parks, " + orchards + " in orchards)");
            // Central Park in downtown Davis.
            Check(Near(trees, Context(place), 38.5456, -121.7446, 60) > 0, "Davis Central Park has trees");
            return 3;
        }

        private static async Task<int> AFailedCoverDownloadLeavesTheOtherLayersIntact()
        {
            TestPlace place = TestPlaces.Innsbruck;
            ISourceData? recorded = TestPlaces.OpenRecording(place);
            if (recorded == null) return 0;
            var without = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water }, place.MapSizeMetres);
            ImportResult expected = await ImportPlanner.PlanAsync(without, recorded, null, CancellationToken.None);
            var with = new ImportRequest(place.Latitude, place.Longitude, new[] { Layer.Terrain, Layer.Water, Layer.Trees }, place.MapSizeMetres);
            ImportResult result = await ImportPlanner.PlanAsync(with, new FailingSource(recorded, r => r.Identity.Provider.ProviderId.Value == "esa-worldcover"), null, CancellationToken.None);

            Check(result.Plan.Terrain != null && result.Plan.Terrain.HeightsR16.SequenceEqual(expected.Plan.Terrain!.HeightsR16), "the terrain is unchanged: " + Reasons(result));
            Check(result.Plan.Water != null && result.Plan.Water.Bodies.Count == expected.Plan.Water!.Bodies.Count, "the water is unchanged: " + Reasons(result));
            LayerReport trees = result.Report.Layers.Single(l => l.Layer == Layer.Trees);
            Check(trees.Entries.Any(e => e.Outcome == Outcome.Skipped && e.Feature == "Tree cover" && e.Reason.Contains("download failed") && e.Reason.Contains("network unreachable")),
                "the report says the tree cover download failed: " + Reasons(result));
            TreesPlan? plan = result.Plan.Trees;
            Check(plan != null && plan.Count > 0 && Enumerable.Range(0, plan.Count).All(i => plan.Origin(i) != TreeOrigin.TreeCover),
                "parks and orchards still get trees: " + (plan?.Count ?? 0));
            return 4;
        }

        private static int AKeepClearAreaRemovesTheTreesInside()
        {
            // A road corridor 20 m wide crossing a forest from west to east.
            var line = new List<Cs2HorizontalCoordinate> { new Cs2HorizontalCoordinate(-1000, 50), new Cs2HorizontalCoordinate(1000, 50) };
            var road = Trees.KeepClear.Corridors("roads", new[] { ((IReadOnlyList<Cs2HorizontalCoordinate>)line, 10d) });
            var square = new Trees.KeepClear("a test square", (x, z) => x > 300 && x < 500 && z > -500 && z < -300);
            Func<double, double, TreeOrigin?> forest = (x, z) => TreeOrigin.TreeCover;
            Trees.ScatterResult open = Trees.TreeScatter.Scatter(2000, 8, int.MaxValue, forest, new Trees.KeepClear[0], false, CancellationToken.None);
            Trees.ScatterResult cleared = Trees.TreeScatter.Scatter(2000, 8, int.MaxValue, forest, new[] { road, square }, false, CancellationToken.None);

            int insideBefore = Enumerable.Range(0, open.Trees.Count).Count(i => Math.Abs(open.Trees.Z(i) - 50) <= 10);
            int insideAfter = Enumerable.Range(0, cleared.Trees.Count).Count(i => Math.Abs(cleared.Trees.Z(i) - 50) <= 10 || square.Contains(cleared.Trees.X(i), cleared.Trees.Z(i)));
            Check(insideBefore > 100 && insideAfter == 0, "no tree stands in the corridor or the square: " + insideAfter + " (were " + insideBefore + " in the corridor)");
            Check(cleared.KeptClear[0] >= insideBefore - 5 && cleared.KeptClear[1] > 300, "each keep-clear area counts what it removed: " + cleared.KeptClear[0] + ", " + cleared.KeptClear[1]);
            Check(cleared.Trees.Count + cleared.KeptClear.Sum() == open.Trees.Count, "trees outside the areas are untouched");
            return 3;
        }

        private static int[] Quadrants(TreesPlan trees)
        {
            var q = new int[4];
            for (int i = 0; i < trees.Count; i++) q[(trees.X(i) < 0 ? 0 : 1) + (trees.Z(i) < 0 ? 0 : 2)]++;
            return q;
        }

        private static Dictionary<(int, int), int> Blocks(TreesPlan trees)
        {
            var blocks = new Dictionary<(int, int), int>();
            for (int i = 0; i < trees.Count; i++)
            {
                var key = ((int)Math.Floor(trees.X(i) / 500), (int)Math.Floor(trees.Z(i) / 500));
                blocks[key] = (blocks.TryGetValue(key, out int n) ? n : 0) + 1;
            }
            return blocks;
        }

        private sealed class FailingSource : ISourceData
        {
            private readonly ISourceData _inner;
            private readonly Func<Providers.Networking.DownloadRequestSpec, bool> _fails;

            public FailingSource(ISourceData inner, Func<Providers.Networking.DownloadRequestSpec, bool> fails) { _inner = inner; _fails = fails; }

            public Task<SourceResponse> FetchAsync(Providers.Networking.DownloadRequestSpec request, CancellationToken token) =>
                _fails(request) ? Task.FromResult(SourceResponse.Failed(null, "network unreachable")) : _inner.FetchAsync(request, token);
        }

        internal static async Task<ImportResult?> Plan(TestPlace place, TreeDensity density, params Layer[] layers)
        {
            ISourceData? source = TestPlaces.OpenRecording(place);
            if (source == null)
            {
                Console.WriteLine("SKIP " + place.Name + " trees: no recording at " + TestPlaces.RecordingFolder(place)
                    + ". Record it with: dotnet run --project tests/WorldEngine.Core.Tests -c Release -- record " + place.Name);
                return null;
            }
            var request = new ImportRequest(place.Latitude, place.Longitude, layers, place.MapSizeMetres) { TreeDensity = density };
            return await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
        }

        private static int Near(TreesPlan trees, MapCoordinateContext context, double latitude, double longitude, double radius)
        {
            Cs2HorizontalCoordinate p = context.RealToCS2(new Wgs84Coordinate(latitude, longitude));
            int n = 0;
            for (int i = 0; i < trees.Count; i++)
            {
                double dx = trees.X(i) - p.X, dz = trees.Z(i) - p.Z;
                if (dx * dx + dz * dz <= radius * radius) n++;
            }
            return n;
        }

        private static MapCoordinateContext Context(TestPlace place) =>
            MapCoordinateContext.CreateSquare(new Wgs84Coordinate(place.Latitude, place.Longitude), place.MapSizeMetres);

        internal static string Reasons(ImportResult result) =>
            string.Join("; ", result.Report.Layers.SelectMany(l => l.Entries.Select(e => l.Layer + " " + e.Outcome + " " + e.Feature + " (" + e.Count + "): " + e.Reason)));

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
