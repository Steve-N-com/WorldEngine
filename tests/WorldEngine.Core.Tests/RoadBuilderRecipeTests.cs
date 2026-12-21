using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using WorldEngine.Core.Import;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Tests
{
    internal static class RoadBuilderRecipeTests
    {
        public static int Run()
        {
            var expected = new (string Id, int Forward, int Backward, int Width)[]
            {
                ("local-1-plus-1", 1, 1, 10), ("oneway-1", 1, 0, 7), ("alley-oneway-1", 1, 0, 5), ("alley-1-plus-1", 1, 1, 8),
                ("local-single-sidewalk", 1, 1, 9), ("oneway-1-parking", 1, 0, 9), ("local-single-parking", 1, 1, 12),
                ("local-double-parking", 1, 1, 16), ("local-bike", 1, 1, 13), ("oneway-2", 2, 0, 10), ("oneway-3", 3, 0, 13),
                ("collector-2-plus-1", 2, 1, 13), ("arterial-2-plus-2", 2, 2, 16), ("arterial-2-plus-2-median", 2, 2, 18)
            };
            Check(RoadBuilderRecipe.All.Select(r => (r.Id, r.ForwardLanes, r.BackwardLanes, r.TargetWidthMeters))
                .SequenceEqual(expected.Select(r => ("WorldEngine." + r.Id + ".v2", r.Forward, r.Backward, (double)r.Width))),
                "all stable IDs, expected lanes and widths");
            foreach (var r in RoadBuilderRecipe.All)
            {
                Check(r.Sections.Count(s => s.Name == "Car Drive Section 3" && !s.Invert) == r.ForwardLanes
                    && r.Sections.Count(s => s.Name == "Car Drive Section 3" && s.Invert) == r.BackwardLanes,
                    r.Id + " has the expected lane sections and directions");
                Check(r.Matches(Observed(r)) && !r.Matches(Observed(r, width: r.TargetWidthMeters + 1))
                    && !r.Matches(Observed(r, ground: false)), r.Id + " requires matching, placeable geometry");
            }

            RoadCatalogue vanilla = RoadsLayerTests.FixtureCatalogue();
            RoadCatalogue catalogue = OfflineCatalogue(vanilla);
            Check(RoadCatalogue.Parse(catalogue.ToText()).ToText() == catalogue.ToText(), "custom capabilities round-trip in the export");
            RoadTypeChoice Local(RoadCatalogue from, int level, params (string Tag, string Value)[] tags) =>
                from.FindStreet(RoadClass.Residential, RoadDirection.TwoWay, 1, tags.Any(t => t.Tag == "cycleway"),
                    tags.ToDictionary(t => t.Tag, t => t.Value, StringComparer.Ordinal), level)!;
            Check(Local(catalogue, 0).Best.PrefabId == "RoadBuilderPrefab:WorldEngine.local-1-plus-1.v2"
                && Local(catalogue, 0).VanillaFallback?.PrefabId == vanilla.Find(RoadClass.Residential, RoadDirection.TwoWay, 1)!.Best.PrefabId,
                "a narrow 1+1 street records the original vanilla choice");
            Check(Local(catalogue, 0, ("width", "16 m")).Best.PrefabId == "RoadPrefab:Small Road", "an exact-width vanilla road wins");
            Check(Local(catalogue, 0, ("width", "7"), ("lanes", "3"), ("lanes:forward", "2"), ("lanes:backward", "1")).Best.ForwardLanes == 2,
                "consistent directional lanes outrank width");
            Check(Local(catalogue, 0, ("cycleway", "lane")).Best.PrefabId.EndsWith(".local-bike.v2", StringComparison.Ordinal)
                && Local(catalogue, 0, ("parking:right", "lane")).Best.PrefabId.EndsWith(".local-single-parking.v2", StringComparison.Ordinal),
                "mapped bike and parking lanes influence the choice");
            RoadCatalogue unmeasured = vanilla.WithRoadBuilderTypes(new[] { Observed(RoadBuilderRecipe.All[0], elevated: true) });
            Check(Local(unmeasured, 1).Best.IsRoadBuilder && !Local(unmeasured, -1).Best.IsRoadBuilder,
                "grade requires a measured composition for that level");
            Check(!catalogue.FindStreet(RoadClass.Trunk, RoadDirection.TwoWay, 1, false, new Dictionary<string, string>(), 0)!.Best.IsRoadBuilder
                && !catalogue.FindStreet(RoadClass.Trunk, RoadDirection.OneWay, 1, false,
                    new Dictionary<string, string> { ["highway"] = "trunk_link" }, 0)!.Best.IsRoadBuilder, "trunk roads and links use vanilla");
            Check(catalogue.FindStreet(RoadClass.Residential, RoadDirection.OneWay, 1, false,
                new Dictionary<string, string> { ["oneway"] = "-1", ["parking:left"] = "lane" }, 0)!.Best.PrefabId
                .EndsWith(".oneway-1-parking.v2", StringComparison.Ordinal), "one-way reversal keeps parking on the mapped side");
            RoadType Street(RoadClass roadClass, RoadDirection direction, int lanes, params (string Key, string Value)[] tags) =>
                catalogue.FindStreet(roadClass, direction, lanes, false,
                    tags.ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal), 0)!.Best;
            foreach (RoadClass street in new[] { RoadClass.Residential, RoadClass.Unclassified, RoadClass.Tertiary, RoadClass.Secondary, RoadClass.Primary })
                Check(Street(street, RoadDirection.OneWay, 1, ("sidewalk:both", "separate")).PrefabId.EndsWith(".oneway-1.v2", StringComparison.Ordinal),
                    street + " with separately mapped sidewalks keeps a full-width one-way street");
            Check(Street(RoadClass.Residential, RoadDirection.TwoWay, 1, ("sidewalk", "no")).PrefabId.EndsWith(".local-1-plus-1.v2", StringComparison.Ordinal),
                "a two-way residential street without a width tag keeps the 10 m cross section");
            Check(Street(RoadClass.Residential, RoadDirection.TwoWay, 1, ("sidewalk", "right")).WidthMeters == 10
                && Street(RoadClass.Residential, RoadDirection.OneWay, 3, ("sidewalk:both", "separate")).WidthMeters == 13,
                "the width floor also applies to one-sided and multilane streets");
            Check(Street(RoadClass.Residential, RoadDirection.OneWay, 1, ("sidewalk:both", "separate"), ("parking:lane:both", "parallel")).PrefabId
                .EndsWith(".oneway-1-parking.v2", StringComparison.Ordinal), "mapped kerbside parking selects the 9 m one-way road");
            Check(Street(RoadClass.Residential, RoadDirection.OneWay, 1, ("sidewalk:both", "separate"), ("parking:both", "no")).WidthMeters == 7,
                "a parking prohibition does not add a parking lane");
            Check(Street(RoadClass.Service, RoadDirection.OneWay, 1, ("service", "alley")).PrefabId.EndsWith(".alley-oneway-1.v2", StringComparison.Ordinal)
                && Street(RoadClass.LivingStreet, RoadDirection.TwoWay, 1, ("sidewalk", "no")).PrefabId.EndsWith(".alley-1-plus-1.v2", StringComparison.Ordinal),
                "service and living streets can use the alley cross sections");
            Check(Street(RoadClass.Residential, RoadDirection.OneWay, 1, ("width", "5 m")).WidthMeters == 5
                && Street(RoadClass.Residential, RoadDirection.TwoWay, 1, ("width", "8")).WidthMeters == 8,
                "an explicit narrow width can select either alley");
            return 20 + 2 * RoadBuilderRecipe.All.Count + TramRecipes(vanilla);
        }

        // Ticket 178: each recipe's tram variants keep its sections, lanes and width, with the tram option in the innermost lane.
        private static int TramRecipes(RoadCatalogue vanilla)
        {
            const string tram = "Car Drive Section 3 - Transport Tram Option";
            var all = RoadBuilderRecipe.All.ToDictionary(r => r.Id, StringComparer.Ordinal);
            IReadOnlyList<RoadBuilderRecipe> variants = RoadBuilderRecipe.TramVariants;
            Check(variants.Count == all.Values.Sum(r => r.BackwardLanes == 0 ? 1 : 3)
                && variants.Select(v => v.Id).Concat(all.Keys).Distinct(StringComparer.Ordinal).Count() == variants.Count + all.Count
                && variants.All(v => v.Id.EndsWith(".v2", StringComparison.Ordinal) && v.Id.Contains("-tram", StringComparison.Ordinal)),
                "one tram variant per one-way recipe and three per two-way recipe, with stable distinct IDs");
            foreach (RoadBuilderRecipe v in variants)
            {
                RoadBuilderRecipe plain = all[v.TramOf!];
                Check(v.TargetWidthMeters == plain.TargetWidthMeters && v.ForwardLanes == plain.ForwardLanes && v.BackwardLanes == plain.BackwardLanes
                    && v.Sidewalks == plain.Sidewalks && v.ParkingLanes == plain.ParkingLanes && v.BikeLanes == plain.BikeLanes && v.HasMedian == plain.HasMedian
                    && v.Sections.Count == plain.Sections.Count, v.Id + " keeps the width, lanes and sections of " + plain.Id);
                int[] changed = Enumerable.Range(0, v.Sections.Count).Where(i => v.Sections[i] != plain.Sections[i]).ToArray();
                Check(changed.Length == (v.TramForward ? 1 : 0) + (v.TramBackward ? 1 : 0)
                    && changed.All(i => v.Sections[i].Name == tram && plain.Sections[i].Name == "Car Drive Section 3"
                        && v.Sections[i].Invert == plain.Sections[i].Invert && v.Sections[i].Width == plain.Sections[i].Width)
                    && (!v.TramForward || v.Sections[plain.Sections.ToList().FindIndex(s => s.Name == "Car Drive Section 3" && !s.Invert)].Name == tram)
                    && (!v.TramBackward || v.Sections[plain.Sections.ToList().FindLastIndex(s => s.Name == "Car Drive Section 3" && s.Invert)].Name == tram),
                    v.Id + " has the tram option in the innermost car lane of each tram direction only");
                int f = v.TramForward ? 1 : 0, b = v.TramBackward ? 1 : 0;
                Check(v.MatchesTramComposition(v.ForwardLanes, v.BackwardLanes, f, b, v.TargetWidthMeters + 0.2)
                    && !v.MatchesTramComposition(v.ForwardLanes, v.BackwardLanes, f, b, v.TargetWidthMeters + 0.3)
                    && !v.MatchesTramComposition(v.ForwardLanes, v.BackwardLanes, 1 - f, b, v.TargetWidthMeters)
                    && !v.MatchesTramComposition(v.ForwardLanes, v.BackwardLanes, f, 1 - b, v.TargetWidthMeters)
                    && !v.MatchesTramComposition(v.ForwardLanes - 1, v.BackwardLanes, f, b, v.TargetWidthMeters)
                    && !plain.MatchesTramComposition(plain.ForwardLanes, plain.BackwardLanes, 0, 0, plain.TargetWidthMeters)
                    && v.Matches(Observed(v)), v.Id + " is usable only with one tram track per tram direction, its car lanes and width");
            }
            Check(variants.All(v => v.BackwardLanes > 0 || v.TramForward && !v.TramBackward), "one-way variants carry tram in their direction of travel");

            RoadCatalogue catalogue = TramCatalogue(vanilla, true);
            string text = catalogue.ToText();
            Check(RoadCatalogue.Parse(text).ToText() == text && text.Contains("\tbuiltInTram=both\ttramOf=RoadBuilderPrefab:WorldEngine.local-1-plus-1.v2", StringComparison.Ordinal)
                && text.Contains("\tbuiltInTram=forward\ttramOf=RoadBuilderPrefab:WorldEngine.oneway-2.v2", StringComparison.Ordinal),
                "built-in tram tracks and the plain type round-trip in the export");
            Check(catalogue.RoadBuilderTramTypes.Count == variants.Count && catalogue.RoadBuilderTypes.Count == all.Count
                && catalogue.RoadBuilderTypes.All(t => !t.HasBuiltInTram), "tram variants are kept apart from the street types");
            RoadType local = catalogue.Types.Single(t => t.PrefabId == "RoadBuilderPrefab:WorldEngine.local-1-plus-1.v2");
            Check(catalogue.TramVariant(local, true, true)?.PrefabId == "RoadBuilderPrefab:WorldEngine.local-1-plus-1-tram.v2"
                && catalogue.TramVariant(local, true, false)?.PrefabId == "RoadBuilderPrefab:WorldEngine.local-1-plus-1-tram-forward.v2"
                && catalogue.TramVariant(local, false, true)?.PrefabId == "RoadBuilderPrefab:WorldEngine.local-1-plus-1-tram-backward.v2"
                && TramCatalogue(vanilla, false).TramVariant(local, true, true) == null, "a street type finds its tram variant by direction");
            return 5 + 3 * variants.Count;
        }

        private static RoadType Observed(RoadBuilderRecipe r, bool tram) =>
            new RoadType("RoadBuilderPrefab:" + r.Id, r.TargetWidthMeters, r.ForwardLanes, r.BackwardLanes, r.BackwardLanes == 0,
                false, true, false, 0, 0, r.BikeLanes, r.ParkingLanes, 0, new HeightRange(-0.4, 5), new HeightRange(-2, 5),
                tram, RoadUpgrades.None, 0.5, 0.2, isRoadBuilder: true, sidewalks: r.Sidewalks, hasMedian: r.HasMedian,
                builtInTramForward: r.TramForward, builtInTramBackward: r.TramBackward,
                tramVariantOf: r.TramOf == null ? null : "RoadBuilderPrefab:" + r.TramOf);

        // The catalogue the game reports with Road Builder on: every Road Builder type says it can carry tram
        // tracks (NetInitializeSystem folds composition requirements into m_SideFlagMask), optionally with the tram variants.
        private static RoadCatalogue TramCatalogue(RoadCatalogue vanilla, bool variants) =>
            vanilla.WithRoadBuilderTypes(RoadBuilderRecipe.All.Concat(variants ? RoadBuilderRecipe.TramVariants : Array.Empty<RoadBuilderRecipe>())
                .Select(r => Observed(r, true)));

        internal static RoadType Observed(RoadBuilderRecipe r, double? width = null, bool ground = true, bool elevated = false, bool tunnel = false) =>
            new RoadType("RoadBuilderPrefab:" + r.Id, width ?? r.TargetWidthMeters, r.ForwardLanes, r.BackwardLanes, r.BackwardLanes == 0,
                false, ground, false, 0, 0, r.BikeLanes, r.ParkingLanes, 0, new HeightRange(-0.4, 5), new HeightRange(-2, 5),
                false, RoadUpgrades.None, 0.5, 0.2, isRoadBuilder: true, sidewalks: r.Sidewalks, hasMedian: r.HasMedian,
                supportsElevated: elevated, supportsTunnel: tunnel);

        private static RoadCatalogue OfflineCatalogue(RoadCatalogue vanilla) => vanilla.WithRoadBuilderTypes(RoadBuilderRecipe.All.Select((r, i) =>
            Observed(r, width: i == 0 ? 10 : i == 1 ? 7 : null, elevated: i < 2, tunnel: i < 2)));

        public static async Task<int> Places()
        {
            RoadCatalogue vanilla = RoadsLayerTests.FixtureCatalogue();
            RoadCatalogue off = OfflineCatalogue(vanilla).WithRoadBuilderTypes(Array.Empty<RoadType>());
            var osm = new RoadsCleanupTests.SyntheticOsm().Node(1, -130, 0).Node(2, 0, 0).Node(3, 30, 0)
                .Way(10, new[] { ("highway", "tertiary"), ("name", "City Street"), ("oneway", "yes"), ("width", "5") }, 1, 2)
                .Way(11, new[] { ("highway", "tertiary"), ("name", "City Street"), ("oneway", "yes") }, 2, 3);
            var (mixed, _) = await osm.PlanAsync(OfflineCatalogue(vanilla));
            var block = mixed!.Submissions.Where(p => p.Name == "City Street").ToArray();
            Check(block.Select(p => p.PieceId).Distinct().Count() == 1 && block.All(p => SurfaceStreets.IsBlock(p)
                && p.PrefabId.EndsWith(".oneway-1.v2", StringComparison.Ordinal)),
                "a long alley-width way cannot narrow the ordinary street in the same block");
            int checks = 1;
            foreach (TestPlace place in TestPlaces.All.Where(p => Directory.Exists(Path.Combine(TestPlaces.RecordingFolder(p), "requests"))))
            {
                ISourceData source = TestPlaces.OpenRecording(place)!;
                ImportResult baseline = await Plan(place, source, vanilla);
                ImportResult disabled = await Plan(place, source, off);
                Check(Snapshot(baseline).SequenceEqual(Snapshot(disabled)), place.Name + " has the same plan and report with the box off");
                checks++;
            }
            if (TestPlaces.OpenRecording(TestPlaces.Davis) is { } davis)
            {
                CheckCustomPlan((await Plan(TestPlaces.Davis, davis, OfflineCatalogue(vanilla))).Plan.Roads!, OfflineCatalogue(vanilla));
                checks += 4;
            }
            if (TestPlaces.OpenRecording(TestPlaces.SanFrancisco) is { } sanFrancisco)
                checks += await SanFranciscoTramStreets(sanFrancisco, RailTests.FixtureCatalogue());
            return checks;
        }

        // Ticket 178: on the recorded San Francisco place, street blocks the plan gives tram tracks take the tram
        // variant of their Road Builder type; everything else in the plan is byte-identical to the plan without variants.
        private static async Task<int> SanFranciscoTramStreets(ISourceData source, RoadCatalogue vanilla)
        {
            TestPlace place = TestPlaces.SanFrancisco;
            RoadCatalogue with = TramCatalogue(vanilla, true), without = TramCatalogue(vanilla, false);
            ImportResult a = await Plan(place, source, with, Layer.Rail), b = await Plan(place, source, without, Layer.Rail);
            var types = with.Types.ToDictionary(t => t.PrefabId, StringComparer.Ordinal);
            RoadSubmission[] tram = a.Plan.Roads!.Submissions.ToArray(), plain = b.Plan.Roads!.Submissions.ToArray();
            var options = new JsonSerializerOptions { ReferenceHandler = ReferenceHandler.IgnoreCycles };
            Check(tram.Length == plain.Length, "San Francisco plans the same road pieces with tram variants");
            int same = 0, swappedPieces = 0;
            var deltas = new SortedDictionary<double, int>();
            for (int i = 0; i < tram.Length; i++)
            {
                RoadType t = types[tram[i].PrefabId], p = types[plain[i].PrefabId];
                string jt = JsonSerializer.Serialize(tram[i], options), jp = JsonSerializer.Serialize(plain[i], options);
                if (!t.HasBuiltInTram)
                {
                    Check(jt == jp, "San Francisco piece " + tram[i].PieceId + " without a tram variant is unchanged");
                    same++;
                    continue;
                }
                Check(t.TramVariantOf == p.PrefabId && plain[i].TramTracks != RoadTramTracks.None
                    && jt.Replace("\"" + t.PrefabId + "\"", "\"" + p.PrefabId + "\"", StringComparison.Ordinal) == jp,
                    "San Francisco piece " + tram[i].PieceId + " changes only its type to the tram variant of " + p.PrefabId);
                Check(t.WidthMeters == p.WidthMeters && t.ForwardLanes == p.ForwardLanes && t.BackwardLanes == p.BackwardLanes && t.OneWay == p.OneWay
                    && t.BikeLanes == p.BikeLanes && t.ParkingLanes == p.ParkingLanes && t.Sidewalks == p.Sidewalks && t.HasMedian == p.HasMedian,
                    "San Francisco piece " + tram[i].PieceId + " keeps its width, car lanes and direction");
                Check(t.BuiltInTramForward == (p.OneWay || (plain[i].TramTracks & RoadTramTracks.Forward) != 0)
                    && t.BuiltInTramBackward == (!p.OneWay && (plain[i].TramTracks & RoadTramTracks.Backward) != 0),
                    "San Francisco piece " + tram[i].PieceId + " gets tram tracks in the mapped directions");
                deltas.TryGetValue(t.WidthMeters - p.WidthMeters, out int n);
                deltas[t.WidthMeters - p.WidthMeters] = n + 1;
                swappedPieces++;
            }
            var blocks = tram.Where(s => types[s.PrefabId].HasBuiltInTram).GroupBy(s => s.PieceId, StringComparer.Ordinal).ToArray();
            Check(blocks.Length > 0, "San Francisco has street blocks with a tram variant");
            var byPiece = tram.ToLookup(s => s.PieceId, StringComparer.Ordinal);
            Check(blocks.All(g => byPiece[g.Key].All(s => s.PrefabId == g.First().PrefabId)), "a tram variant covers its whole street block");
            // Every Road Builder street block carrying the same tram tracks all along gets a variant (a one-way block only in its direction of travel).
            var plainTypes = without.Types.ToDictionary(t => t.PrefabId, StringComparer.Ordinal);
            string[] missed = plain.Where(s => plainTypes[s.PrefabId].IsRoadBuilder).GroupBy(s => s.PieceId, StringComparer.Ordinal)
                .Where(g => g.Select(s => s.TramTracks).Distinct().Count() == 1 && g.First().TramTracks != RoadTramTracks.None
                    && !(plainTypes[g.First().PrefabId].OneWay && g.First().TramTracks == RoadTramTracks.Backward))
                .Where(g => !blocks.Any(x => x.Key == g.Key)).Select(g => g.Key).ToArray();
            Check(missed.Length == 0, "every uniformly tram-carrying Road Builder block gets a tram variant; missed " + string.Join(", ", missed.Take(5)));
            // The variants carry tram lanes the plain types lack, so open track ends can move onto other street ends;
            // every track piece is the same apart from the tracks with an end moved onto a street.
            string[] Moved(ImportResult r) => r.Plan.Rail!.Tracks.Submissions.Where(s => s.StartEndpoint.StartsWith("rail:street:", StringComparison.Ordinal)
                || s.EndEndpoint.StartsWith("rail:street:", StringComparison.Ordinal)).Select(s => s.PieceId).ToArray();
            var movedTracks = new HashSet<string>(Moved(a).Concat(Moved(b)), StringComparer.Ordinal);
            string Unmoved(ImportResult r) => JsonSerializer.Serialize(r.Plan.Rail!.Tracks.Submissions.Where(s => !movedTracks.Contains(s.PieceId)), options);
            Console.WriteLine("    San Francisco street tram ends with variants: " + a.Plan.Rail!.StreetEndNote + "; without: " + b.Plan.Rail!.StreetEndNote);
            int movedEnds = int.Parse(a.Plan.Rail.StreetEndNote?.Split(": ")[1].Split(' ')[0] ?? "0", System.Globalization.CultureInfo.InvariantCulture);
            // (Five until 2026-12-03: Church Street's two carriageways north of Duboce Avenue are one road since
            // DoubledRoads, the tracks run on the street through the junction at (-856, -711), and no track ends there.)
            Check(movedEnds >= 4 && movedTracks.Count > 0, "San Francisco moves open tram track ends onto the ends of its streets' tram tracks (" + movedEnds + ")");
            Check(Unmoved(a) == Unmoved(b) && a.Plan.Rail.Tracks.Submissions.Select(s => s.PieceId).Distinct().SequenceEqual(b.Plan.Rail!.Tracks.Submissions.Select(s => s.PieceId).Distinct())
                && a.Plan.Rail.StreetTramPieces == b.Plan.Rail.StreetTramPieces, "San Francisco plans the same standalone track and street tram pieces, apart from ends moved onto streets");
            CheckCustomPlan(a.Plan.Roads!, with);
            int kept = plain.Where(s => plainTypes[s.PrefabId].IsRoadBuilder && s.TramTracks != RoadTramTracks.None)
                .Select(s => s.PieceId).Distinct(StringComparer.Ordinal).Count() - blocks.Length;
            Console.WriteLine($"    San Francisco tram variants: {blocks.Length} street blocks, {swappedPieces} pieces, {same} pieces unchanged, "
                + $"{kept} Road Builder blocks with tram on part of them keep their type; width delta "
                + string.Join(", ", deltas.Select(d => d.Key.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " m x " + d.Value))
                + "; " + string.Join(", ", blocks.GroupBy(g => g.First().PrefabId).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => g.Key.Replace("RoadBuilderPrefab:WorldEngine.", "", StringComparison.Ordinal) + " " + g.Count())));
            // Ticket 179: the directions of the street pieces' tram tracks, and why the Road Builder blocks that keep their type do.
            RoadSubmission[] carrying = plain.Where(s => s.TramTracks != RoadTramTracks.None).ToArray();
            string Reason(IGrouping<string, RoadSubmission> g)
            {
                RoadTramTracks[] mapped = g.Select(s => s.TramTracks).Distinct().ToArray();
                if (mapped.Contains(RoadTramTracks.None)) return "tram on part of the block";
                if (mapped.Length > 1) return "different directions along the block";
                if (plainTypes[g.First().PrefabId].OneWay && mapped[0] == RoadTramTracks.Backward) return "one-way block, tram against it";
                return "other";
            }
            var keptReasons = plain.Where(s => plainTypes[s.PrefabId].IsRoadBuilder).GroupBy(s => s.PieceId, StringComparer.Ordinal)
                .Where(g => g.Any(s => s.TramTracks != RoadTramTracks.None) && !blocks.Any(x => x.Key == g.Key)).GroupBy(Reason).OrderBy(g => g.Key, StringComparer.Ordinal);
            Console.WriteLine("    San Francisco street tram directions: " + carrying.Count(s => s.TramTracks == RoadTramTracks.Forward) + " forward, "
                + carrying.Count(s => s.TramTracks == RoadTramTracks.Backward) + " backward, " + carrying.Count(s => s.TramTracks == RoadTramTracks.Both) + " both pieces; "
                + "blocks keeping their type: " + string.Join(", ", keptReasons.Select(g => g.Count() + " " + g.Key)));
            return 10 + same + 3 * swappedPieces;
        }

        private static async Task<ImportResult> Plan(TestPlace place, ISourceData source, RoadCatalogue catalogue, params Layer[] extra)
        {
            var request = new ImportRequest(place.Latitude, place.Longitude,
                new[] { Layer.Terrain, Layer.Water, Layer.Roads, Layer.Roundabouts, Layer.OutsideConnections }.Concat(extra).ToArray(), place.MapSizeMetres)
            {
                RoadCatalogue = catalogue, DetailLevel = DetailLevel.Everything, RoadRetryPause = TimeSpan.Zero
            };
            ImportResult result = await ImportPlanner.PlanAsync(request, source, null, CancellationToken.None);
            Check(result.Plan.Roads != null, place.Name + " did not plan roads: " + result.Report.ToText());
            return result;
        }

        private static byte[] Snapshot(ImportResult result)
        {
            RoadsPlan plan = result.Plan.Roads!;
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                plan.Submissions, plan.MapEdgeEnds, plan.OutsideConnections, plan.StreetScoreNote, Report = result.Report.ToText()
            }, new JsonSerializerOptions { ReferenceHandler = ReferenceHandler.IgnoreCycles });
        }

        private static RoadSubmission[] CheckCustomPlan(RoadsPlan plan, RoadCatalogue catalogue)
        {
            var types = catalogue.Types.ToDictionary(t => t.PrefabId, StringComparer.Ordinal);
            Check(plan.Submissions.All(s => types.ContainsKey(s.PrefabId)), "the plan uses only catalogued types");
            var pieces = plan.Submissions.Where(s => types[s.PrefabId].IsRoadBuilder).ToArray();
            Check(pieces.Length > 0 && pieces.All(s => s.Level == 0 || (s.Level > 0 ? types[s.PrefabId].SupportsElevated : types[s.PrefabId].SupportsTunnel)),
                "the plan uses custom types only at supported levels");
            Check(plan.Submissions.GroupBy(s => s.PieceId).Where(g => g.Any(SurfaceStreets.IsBlock)).All(g => g.Select(s => s.PrefabId).Distinct().Count() == 1),
                "the plan uses one type per street block: " + string.Join("; ", plan.Submissions.GroupBy(s => s.PieceId).Where(g => g.Any(SurfaceStreets.IsBlock) && g.Select(s => s.PrefabId).Distinct().Count() > 1).Take(4).Select(g => g.Key + " [" + string.Join(", ", g.Select(s => s.SourceId + "=" + s.PrefabId)) + "]")));
            var alternatives = plan.AlternativesFor(pieces).Next();
            var originals = alternatives.Select(a => a.Original).ToHashSet();
            Check(alternatives.Count == pieces.Length && alternatives.All(a => !types[a.Course.PrefabId].IsRoadBuilder),
                "missing vanilla fallback for " + string.Join(", ", pieces.Where(p => !originals.Contains(p)).Take(5)
                    .Select(p => p.PieceId + " " + p.PrefabId + " from " + p.StartEndpoint + " to " + p.EndEndpoint)));
            return pieces;
        }

        public static async Task<int> RunCommand(string[] args)
        {
            if (args.SequenceEqual(new[] { "--test" })) { Run(); await Places(); return PlaceSuites.Report() ? 0 : 1; }            RoadCatalogue vanilla = RoadsLayerTests.FixtureCatalogue();
            RoadCatalogue custom = OfflineCatalogue(vanilla);
            string? cache = args.FirstOrDefault();
            foreach (TestPlace place in new[] { TestPlaces.Honolulu, TestPlaces.HonoluluCity, TestPlaces.SanFrancisco, TestPlaces.Davis, TestPlaces.NewYork }
                .Where(place => args.Length <= 1 || args.Skip(1).Contains(place.Name, StringComparer.Ordinal)))
            {
                ISourceData? source = Directory.Exists(Path.Combine(TestPlaces.RecordingFolder(place), "requests"))
                    ? TestPlaces.OpenRecording(place) : cache == null ? null : new RecordedSourceData(cache, allowSameArea: true);
                if (source == null)
                {
                    Console.WriteLine(place.Name + ": no recording");
                    continue;
                }
                var baseline = (await Plan(place, source, vanilla)).Plan.Roads!;
                var plan = (await Plan(place, source, custom)).Plan.Roads!;
                Console.WriteLine(FormattableString.Invariant($"{place.Name} ({plan.Source}, {place.MapSizeMetres / 1000:0.###} km)"));
                Console.WriteLine("vanilla " + baseline.StreetScoreNote);
                Console.WriteLine("custom  " + plan.StreetScoreNote);
                RoadSubmission[] pieces = CheckCustomPlan(plan, custom);
                foreach (var g in pieces.Where(p => p.Level == 0).GroupBy(s => s.PrefabId).OrderBy(g => g.Key, StringComparer.Ordinal))
                {
                    var example = g.FirstOrDefault(s => s.Name.Length > 0);
                    Console.WriteLine($"{g.Key} {g.Select(s => s.PieceId).Distinct().Count()} blocks"
                        + (example == null ? "" : $" ({example.Name}, {example.SourceId})"));
                }
                Console.WriteLine("total custom ground blocks " + pieces.Where(p => p.Level == 0).Select(s => s.PieceId).Distinct().Count()
                    + ", custom pieces including grades " + pieces.Length);
            }
            return 0;
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Road Builder: " + message);
        }
    }
}
