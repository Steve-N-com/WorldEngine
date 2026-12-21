using System;
using System.Collections.Generic;
using System.Linq;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Tests
{
    /// <summary>
    /// The end-of-Import water check: what share of a lake's or river's planned water the game holds
    /// decides whether it is built, approximated or skipped in the Import report.
    /// </summary>
    internal static class WaterCoverageTests
    {
        private static int _checks;

        public static int Run()
        {
            _checks = 0;
            Check(!WaterCoverage.Settled(new float[] { 1, 2 }, new float[] { 2, 1 }), "moving water can have the same volume");
            Check(WaterCoverage.Settled(new float[] { 1, 2 }, new float[] { 1.04f, 2 }), "small ripples settle");
            Check(!WaterCoverage.Settled(new float[] { float.NaN }, new float[] { 0 }), "invalid depths never count as settled");
            Check(!WaterCoverage.Settled(Array.Empty<float>(), Array.Empty<float>()), "no readings cannot prove stability");
            var sea = new bool[64 * 64];
            sea[0] = true;
            var land = new WaterPlan(64, 1024, sea, Array.Empty<WaterBody>());
            var dry = WaterCoverage.DryPoints(land).ToArray();
            Check(dry.Length > 3900 && dry.All(p => p.X > -480 || p.Z < 480), "skip the sea cell and nearby shore");
            Check(WaterCoverage.DryReport(dry, new float[dry.Length]).StartsWith("Water at 0 of"), "dry sample count");
            Check(WaterCoverage.DryReport(dry.Take(2).ToArray(), new float[] { 0.24f, 0.5f }).StartsWith("Water at 1 of 2"), "report flooding above the wet threshold");
            ALakeTheGameHoldsMostlyIsBuilt();
            AHalfEmptyLakeIsApproximatedWithItsShare();
            AnAlmostDryLakeIsSkippedWithItsShare();
            BodiesOfOneFeatureAreJudgedTogether();
            AnApproximatedRiverStaysApproximatedWhenFull();
            WaterOutsideTheShoreIsCountedNotJudged();
            TheDavisRunThatClaimedDryLakesFullIsNotBuilt();
            WaterABitAbovePlanIsHeldButALakeThatSpillsIsApproximated();
            Console.WriteLine("Water coverage tests: PASS (" + _checks + ")");
            return _checks;
        }

        /// <summary>A lake with ten check points, each planned 2 m deep.</summary>
        private static WaterBody Lake(string feature, double x = 0d) =>
            new WaterBody(WaterBodyKind.Lake, feature, 10d, new WaterSource[0], null,
                Enumerable.Range(0, 10).Select(i => new WaterCheckPoint(x + i * 7d, 0d, 2d)));

        private static WaterPlan Plan(params WaterBody[] bodies) =>
            new WaterPlan(4, 28d, new bool[16], bodies);

        private static ImportReport Report(params ReportEntry[] water) =>
            new ImportReport(new[] { new LayerReport(Layer.Water, water) });

        private static void ALakeTheGameHoldsMostlyIsBuilt()
        {
            WaterPlan plan = Plan(Lake("Lake A"));
            // 8 of 10 points hold at least 0.25 m.
            float[] depths = { 2f, 2f, 1.5f, 1f, 0.5f, 0.3f, 0.25f, 0.4f, 0.1f, 0f };
            Check(WaterCoverage.Points(plan).Count == 10, "the check samples every planned check point");
            IReadOnlyList<WaterCoverageResult> results = WaterCoverage.Measure(plan, depths);
            WaterCoverageResult lake = results.Single();
            Check(lake.Feature == "Lake A" && lake.Points == 10 && lake.Wet == 8, "8 of 10 points hold water: " + lake.Wet);
            Check(Math.Abs(lake.Share - 0.8) < 1e-9, "share 80%: " + lake.Share);
            Check(Math.Abs(lake.MedianDepth - 0.45) < 1e-6, "median depth is 0.45 m: " + lake.MedianDepth);
            Check(lake.Outcome == Outcome.Built, "80% is built");

            ImportReport report = Report(new ReportEntry(Outcome.Built, "Lake A", "surface 6.5 m (real), bed carved, 3 water source(s)")).WithWaterCoverage(results);
            ReportEntry entry = report.Layers[0].Entries.Single();
            Check(entry.Outcome == Outcome.Built && entry.Reason.Contains("the game holds water in 80% of it"), "built keeps its reason and adds the share: " + entry.Reason);
        }

        private static void AHalfEmptyLakeIsApproximatedWithItsShare()
        {
            WaterPlan plan = Plan(Lake("Lake B"));
            float[] depths = { 2f, 2f, 2f, 2f, 2f, 0f, 0f, 0f, 0f, 0f };
            WaterCoverageResult lake = WaterCoverage.Measure(plan, depths).Single();
            Check(lake.Outcome == Outcome.Approximated, "50% is approximated");
            ReportEntry entry = Report(new ReportEntry(Outcome.Built, "Lake B", "bed carved")).WithWaterCoverage(new[] { lake }).Layers[0].Entries.Single();
            Check(entry.Outcome == Outcome.Approximated && entry.Reason.StartsWith("the game holds water in only 50% of the lake", StringComparison.Ordinal),
                "the reason names the share: " + entry.Reason);
        }

        private static void AnAlmostDryLakeIsSkippedWithItsShare()
        {
            WaterPlan plan = Plan(Lake("Lake C"));
            float[] depths = { 2f, 0.1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f };
            WaterCoverageResult lake = WaterCoverage.Measure(plan, depths).Single();
            Check(lake.Outcome == Outcome.Skipped && Math.Abs(lake.Share - 0.1) < 1e-9, "10% is skipped");
            ReportEntry entry = Report(new ReportEntry(Outcome.Built, "Lake C", "bed carved")).WithWaterCoverage(new[] { lake }).Layers[0].Entries.Single();
            Check(entry.Outcome == Outcome.Skipped && entry.Reason.StartsWith("the game holds water in only 10% of the lake", StringComparison.Ordinal),
                "skipped says how little: " + entry.Reason);
        }

        private static void BodiesOfOneFeatureAreJudgedTogether()
        {
            // A river planned as two runs: one full, one dry; together half held.
            WaterBody a = new WaterBody(WaterBodyKind.River, "River R", 5d, new WaterSource[0], null, new[] { new WaterCheckPoint(0, 0, 3), new WaterCheckPoint(7, 0, 3) });
            WaterBody b = new WaterBody(WaterBodyKind.River, "River R", 5d, new WaterSource[0], null, new[] { new WaterCheckPoint(14, 0, 3), new WaterCheckPoint(21, 0, 3) });
            WaterPlan plan = Plan(a, b, new WaterBody(WaterBodyKind.Sea, "Sea", 0d, new WaterSource[0]));
            Check(WaterCoverage.Points(plan).Count == 4, "the sea has no check points");
            IReadOnlyList<WaterCoverageResult> results = WaterCoverage.Measure(plan, new float[] { 3f, 3f, 0f, 0f });
            Check(results.Count == 1 && results[0].Points == 4 && results[0].Wet == 2 && results[0].Outcome == Outcome.Approximated,
                "one result for the river, half held");
            Check(WaterCoverage.Describe(results[0]).Contains("river"), "a river is called a river: " + WaterCoverage.Describe(results[0]));
        }

        private static void AnApproximatedRiverStaysApproximatedWhenFull()
        {
            WaterBody river = new WaterBody(WaterBodyKind.River, "River P", 5d, new WaterSource[0], null, new[] { new WaterCheckPoint(0, 0, 3) });
            WaterCoverageResult result = WaterCoverage.Measure(Plan(river), new float[] { 3f }).Single();
            ReportEntry entry = Report(new ReportEntry(Outcome.Approximated, "River P", "given a channel 25 m wide")).WithWaterCoverage(new[] { result }).Layers[0].Entries.Single();
            Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains("given a channel 25 m wide") && entry.Reason.Contains("100%"),
                "a full river keeps its planned approximation: " + entry.Reason);
        }

        private static void WaterOutsideTheShoreIsCountedNotJudged()
        {
            WaterBody lake = new WaterBody(WaterBodyKind.Lake, "Lake S", 10d, new WaterSource[0], null,
                Enumerable.Range(0, 10).Select(i => new WaterCheckPoint(i * 7d, 0d, 2d)), new[] { new WaterCheckPoint(-35, 0, 0), new WaterCheckPoint(140, 0, 0) });
            WaterPlan plan = Plan(lake);
            Check(WaterCoverage.Points(plan).Count == 12, "the check reads the lake's points, then its outside points");
            float[] depths = Enumerable.Repeat(2f, 10).Concat(new[] { 0.6f, 0f }).ToArray();
            WaterCoverageResult result = WaterCoverage.Measure(plan, depths).Single();
            Check(result.Wet == 10 && result.OutsidePoints == 2 && result.OutsideWet == 1 && result.Outcome == Outcome.Built,
                "water outside the shore is counted apart and does not change the outcome");
            Check(WaterCoverage.Describe(result).Contains("1 of 2 points outside its shore wet"), "the log line says the lake spills: " + WaterCoverage.Describe(result));
        }

        /// <summary>
        /// Replays the game's readings from the Davis run of build 0697b049 (game 1.6.4f1), where
        /// every lake was dry on screen: the check read 6.59 m where 4.02 m was planned with water at
        /// every point outside the shore, and 476.24 m in Putah Creek where 2.28 m was planned, and
        /// reported all of them built. Water far above the planned surface is not the planned water.
        /// </summary>
        private static void TheDavisRunThatClaimedDryLakesFullIsNotBuilt()
        {
            WaterBody lake = new WaterBody(WaterBodyKind.Lake, "Lake at 38.5864, -121.7033", 6.5d, new WaterSource[0], null,
                Enumerable.Range(0, 10).Select(i => new WaterCheckPoint(i * 7d, 0d, 4.02d)),
                Enumerable.Range(0, 4).Select(i => new WaterCheckPoint(-35d - i * 7d, 0d, 0d)));
            WaterBody creek = new WaterBody(WaterBodyKind.River, "River Putah Creek", 5d, new WaterSource[0], null,
                Enumerable.Range(0, 10).Select(i => new WaterCheckPoint(i * 7d, 700d, 2.28d)));
            WaterPlan plan = Plan(lake, creek);
            float[] depths = Enumerable.Repeat(6.59f, 10).Concat(Enumerable.Repeat(1.2f, 4)).Concat(Enumerable.Repeat(476.24f, 10)).ToArray();
            IReadOnlyList<WaterCoverageResult> results = WaterCoverage.Measure(plan, depths);
            Check(results.All(r => r.Outcome != Outcome.Built), "no lake or river that far above its plan is built: "
                + string.Join("; ", results.Select(WaterCoverage.Describe)));
            WaterCoverageResult river = results.Single(r => r.Kind == WaterBodyKind.River);
            Check(river.Outcome == Outcome.Skipped && river.TooDeep == 10, "476 m where 2.28 m was planned is not the river: " + WaterCoverage.Describe(river));
            Check(WaterCoverage.Describe(river).Contains("10 far deeper than planned"), "the log line says so: " + WaterCoverage.Describe(river));
        }

        private static void WaterABitAbovePlanIsHeldButALakeThatSpillsIsApproximated()
        {
            WaterBody lake = new WaterBody(WaterBodyKind.Lake, "Lake T", 10d, new WaterSource[0], null,
                Enumerable.Range(0, 10).Select(i => new WaterCheckPoint(i * 7d, 0d, 2d)),
                Enumerable.Range(0, 4).Select(i => new WaterCheckPoint(-35d - i * 7d, 0d, 0d)));
            WaterPlan plan = Plan(lake);
            WaterCoverageResult held = WaterCoverage.Measure(plan, Enumerable.Repeat(3.5f, 10).Concat(new[] { 0f, 0f, 0f, 0.3f }).ToArray()).Single();
            Check(held.Wet == 10 && held.Outcome == Outcome.Built, "1.5 m above the plan still holds the lake: " + WaterCoverage.Describe(held));
            WaterCoverageResult spills = WaterCoverage.Measure(plan, Enumerable.Repeat(2f, 10).Concat(new[] { 1f, 1f, 1f, 0f }).ToArray()).Single();
            Check(spills.Outcome == Outcome.Approximated, "a full lake with water at most points outside its shore spills: " + WaterCoverage.Describe(spills));
            ReportEntry entry = Report(new ReportEntry(Outcome.Built, "Lake T", "bed carved")).WithWaterCoverage(new[] { spills }).Layers[0].Entries.Single();
            Check(entry.Outcome == Outcome.Approximated && entry.Reason.Contains("spills over its shore"), "the report says it spills: " + entry.Reason);
        }

        private static void Check(bool condition, string what)
        {
            _checks++;
            if (!condition) throw new Exception("Check failed: " + what);
        }
    }
}
