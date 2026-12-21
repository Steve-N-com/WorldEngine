using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The end-of-Import water check: what a player sees. The Mod reads the game's water depth at
    /// every check point of the plan (<see cref="Points"/>, in that order); the share of a lake's,
    /// river's or canal's points holding at least <see cref="WetDepthMetres"/> decides its outcome.
    /// Bodies with one feature name (a river planned as several runs) are judged together.
    /// </summary>
    public static class WaterCoverage
    {
        /// <summary>Check points per water body at most.</summary>
        public const int MaximumPointsPerBody = 300;

        /// <summary>A point holds water when the game has at least this much there, in metres.</summary>
        public const double WetDepthMetres = 0.25;

        /// <summary>
        /// A point holds its planned water only up to this much deeper than planned: deeper water is
        /// not the planned lake or river (a flood, or water the game holds at another level).
        /// </summary>
        public const double MaximumExcessMetres = 2d;

        /// <summary>True when a game depth is the planned water at a point planned <paramref name="plannedDepth"/> deep.</summary>
        public static bool Holds(double depth, double plannedDepth) => depth >= WetDepthMetres && depth <= plannedDepth + MaximumExcessMetres;

        /// <summary>At least this share held is built; at least <see cref="ApproximatedShare"/> is approximated; less is skipped.</summary>
        public const double BuiltShare = 0.7, ApproximatedShare = 0.2;

        // Compare the same locations twice. A river draining into a lake can leave total volume
        // unchanged. Ignore small ripples, but keep waiting if over 5% change by more than 10 cm.
        public static bool Settled(IReadOnlyList<float> before, IReadOnlyList<float> after)
        {
            if (before.Count == 0 || before.Count != after.Count) return false;
            int changing = 0;
            for (int i = 0; i < before.Count; i++)
            {
                float change = Math.Abs(before[i] - after[i]);
                if (float.IsNaN(change) || float.IsInfinity(change)) return false;
                if (change > 0.1f) changing++;
            }
            return changing * 20 <= before.Count;
        }

        // A sparse map-wide check, separate from each lake's existing shore probes.
        // Discard sites on water or near a mapped bank. This reports samples, never a flooded area.
        public static IEnumerable<WaterCheckPoint> DryPoints(WaterPlan plan)
        {
            double step = plan.MapSizeMetres / 64;
            for (int row = 0; row < 64; row++)
            for (int col = 0; col < 64; col++)
            {
                double x = (col - 31.5) * step, z = (row - 31.5) * step;
                if (Clear(x, z)) yield return new WaterCheckPoint(x, z, 0);
            }

            bool Clear(double x, double z)
            {
                for (int i = -4; i <= 4; i++)
                for (int j = -4; j <= 4; j++)
                    if (plan.IsWaterAt(x + i * 8, z + j * 8)) return false;
                return true;
            }
        }

        public static string DryReport(IReadOnlyList<WaterCheckPoint> points, IReadOnlyList<float> depths)
        {
            if (points.Count != depths.Count) throw new ArgumentException("One depth per dry point required.");
            int wet = 0, deepest = -1;
            for (int i = 0; i < depths.Count; i++)
            {
                if (float.IsNaN(depths[i]) || float.IsInfinity(depths[i])) return "Dry land check unavailable (invalid depths).";
                if (depths[i] < WetDepthMetres) continue;
                wet++;
                if (deepest < 0 || depths[i] > depths[deepest]) deepest = i;
            }
            string text = FormattableString.Invariant($"Water at {wet} of {points.Count} samples on planned dry land (at least {WetDepthMetres} m deep)");
            if (deepest < 0) return text;
            WaterCheckPoint p = points[deepest];
            return text + FormattableString.Invariant($". Deepest sample {depths[deepest]:0.00} m at map X {p.X:0}, Z {p.Z:0}");
        }

        /// <summary>Every check point of the plan's lakes, rivers and canals, body by body: its check points, then its outside points.</summary>
        public static IReadOnlyList<WaterCheckPoint> Points(WaterPlan plan)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            return plan.Bodies.Where(b => b.Kind != WaterBodyKind.Sea).SelectMany(b => b.CheckPoints.Concat(b.OutsidePoints)).ToArray();
        }

        /// <summary>
        /// One result per water feature, in plan order, from the game's depths at <see cref="Points"/>
        /// (same order and count). A feature without check points is not judged.
        /// </summary>
        public static IReadOnlyList<WaterCoverageResult> Measure(WaterPlan plan, IReadOnlyList<float> depths)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (depths == null) throw new ArgumentNullException(nameof(depths));
            int expected = Points(plan).Count;
            if (depths.Count != expected) throw new ArgumentException("Expected " + expected + " depths, one per check point.", nameof(depths));

            var order = new List<string>();
            var game = new Dictionary<string, List<double>>(StringComparer.Ordinal);
            var planned = new Dictionary<string, List<double>>(StringComparer.Ordinal);
            var cells = new Dictionary<string, int>(StringComparer.Ordinal);
            var kinds = new Dictionary<string, WaterBodyKind>(StringComparer.Ordinal);
            var outside = new Dictionary<string, int[]>(StringComparer.Ordinal); // points, wet
            var held = new Dictionary<string, int>(StringComparer.Ordinal);
            var tooDeep = new Dictionary<string, int>(StringComparer.Ordinal);
            int index = 0;
            foreach (WaterBody body in plan.Bodies.Where(b => b.Kind != WaterBodyKind.Sea))
            {
                if (body.CheckPoints.Count == 0) { index += body.OutsidePoints.Count; continue; }
                if (!game.ContainsKey(body.Feature))
                {
                    order.Add(body.Feature);
                    game[body.Feature] = new List<double>();
                    planned[body.Feature] = new List<double>();
                    cells[body.Feature] = 0;
                    kinds[body.Feature] = body.Kind;
                    outside[body.Feature] = new int[2];
                    held[body.Feature] = 0;
                    tooDeep[body.Feature] = 0;
                }
                cells[body.Feature] += Math.Max(body.PlannedCells, body.CheckPoints.Count);
                foreach (WaterCheckPoint point in body.CheckPoints)
                {
                    float d = depths[index++];
                    game[body.Feature].Add(float.IsNaN(d) ? 0d : d);
                    planned[body.Feature].Add(point.PlannedDepthMetres);
                    if (float.IsNaN(d)) continue;
                    if (Holds(d, point.PlannedDepthMetres)) held[body.Feature]++;
                    else if (d > point.PlannedDepthMetres + MaximumExcessMetres) tooDeep[body.Feature]++;
                }
                int[] spill = outside[body.Feature];
                for (int k = 0; k < body.OutsidePoints.Count; k++)
                {
                    spill[0]++;
                    if (depths[index++] >= WetDepthMetres) spill[1]++;
                }
            }
            return order.Select(f => new WaterCoverageResult(f, kinds[f], cells[f], game[f].Count, held[f],
                Median(game[f]), Median(planned[f]), outside[f][0], outside[f][1], tooDeep[f])).ToArray();
        }

        /// <summary>
        /// The report after the check: each judged feature becomes the worse of its planned outcome
        /// and its coverage outcome, with the share held in the reason. Skipped features stay as they are.
        /// </summary>
        public static ImportReport WithWaterCoverage(this ImportReport report, IEnumerable<WaterCoverageResult> results)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            Dictionary<string, WaterCoverageResult> byFeature = (results ?? throw new ArgumentNullException(nameof(results)))
                .GroupBy(r => r.Feature, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            return new ImportReport(report.Layers.Select(layer => layer.Layer != Layer.Water ? layer : new LayerReport(Layer.Water, layer.Entries.Select(entry =>
            {
                if (entry.Outcome == Outcome.Skipped || !byFeature.TryGetValue(entry.Feature, out WaterCoverageResult? result)) return entry;
                Outcome outcome = (Outcome)Math.Max((int)entry.Outcome, (int)result.Outcome);
                string measured = Percent(result.Share) + " of " + (result.Outcome == Outcome.Built ? "it" : "the " + Noun(result.Kind))
                    + " (" + result.Wet + " of " + result.Points + " check points at least " + F(WetDepthMetres) + " m deep and at most "
                    + F(MaximumExcessMetres) + " m deeper than planned" + (result.TooDeep > 0 ? ", " + result.TooDeep + " far deeper" : string.Empty)
                    + "; median depth " + F(result.MedianDepth) + " m, " + F(result.PlannedMedianDepth) + " m planned)"
                    + (result.Spills ? "; the water spills over its shore (" + result.OutsideWet + " of " + result.OutsidePoints + " points outside it wet)" : string.Empty);
                string reason = result.Share >= BuiltShare
                    ? (entry.Reason.Length > 0 ? entry.Reason + "; " : string.Empty) + "the game holds water in " + measured
                    : "the game holds water in only " + measured + (entry.Reason.Length > 0 ? "; " + entry.Reason : string.Empty);
                return new ReportEntry(outcome, entry.Feature, reason, entry.Count);
            }), layer.Notes)));
        }

        /// <summary>One line for the log: planned cells, points checked, share held, median depth.</summary>
        public static string Describe(WaterCoverageResult result)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));
            return result.Feature + " (" + Noun(result.Kind) + "): " + result.PlannedCells + " planned cells, " + result.Points + " checked, "
                + Percent(result.Share) + " hold the planned water (" + result.Wet
                + (result.TooDeep > 0 ? ", " + result.TooDeep + " far deeper than planned" : string.Empty) + "), median " + F(result.MedianDepth) + " m of " + F(result.PlannedMedianDepth)
                + " m planned" + (result.OutsidePoints > 0 ? ", " + result.OutsideWet + " of " + result.OutsidePoints + " points outside its shore wet" : string.Empty)
                + " -> " + result.Outcome;
        }

        /// <summary>Centre-line probes per river, creek or canal body at most.</summary>
        public const int MaximumCentreProbesPerBody = 25;

        /// <summary>
        /// Points on the centre line of every river, creek and canal where water is planned, spread
        /// evenly along each course: the deepest part of a channel, so a creek that drains or never
        /// fills shows there first. The Mod reads the game's depth at them in this order.
        /// </summary>
        public static IReadOnlyList<WaterCentreProbe> CentreProbes(WaterPlan plan)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            var probes = new List<WaterCentreProbe>();
            foreach (WaterBody body in plan.Bodies.Where(b => b.Kind == WaterBodyKind.River || b.Kind == WaterBodyKind.Canal))
            {
                List<CoursePoint> wet = body.Course.Where(p => plan.SeedDepthAt(p.X, p.Z) > 0d).ToList();
                int count = Math.Min(wet.Count, MaximumCentreProbesPerBody);
                for (int k = 0; k < count; k++)
                {
                    CoursePoint p = wet[count == 1 ? wet.Count / 2 : (int)((long)k * (wet.Count - 1) / (count - 1))];
                    probes.Add(new WaterCentreProbe(body.Feature, p.X, p.Z, plan.SeedDepthAt(p.X, p.Z)));
                }
            }
            return probes;
        }

        /// <summary>
        /// One log line per feature from the game's depths at <see cref="CentreProbes"/> (same order):
        /// how many centre points hold water, the median depth, and the driest point.
        /// </summary>
        public static IReadOnlyList<string> DescribeCentres(IReadOnlyList<WaterCentreProbe> probes, IReadOnlyList<float> depths)
        {
            if (probes == null) throw new ArgumentNullException(nameof(probes));
            if (depths == null || depths.Count != probes.Count) throw new ArgumentException("Expected one depth per centre probe.", nameof(depths));
            var lines = new List<string>();
            foreach (IGrouping<string, int> feature in Enumerable.Range(0, probes.Count).GroupBy(i => probes[i].Feature))
            {
                List<int> at = feature.ToList();
                List<double> game = at.Select(i => float.IsNaN(depths[i]) ? 0d : depths[i]).ToList();
                int held = at.Count(i => !float.IsNaN(depths[i]) && Holds(depths[i], probes[i].PlannedDepthMetres));
                int driest = at.OrderBy(i => float.IsNaN(depths[i]) ? 0d : depths[i]).First();
                lines.Add("centre of " + feature.Key + ": " + held + " of " + at.Count + " centre points hold water, median " + F(Median(game)) + " m of "
                    + F(Median(at.Select(i => probes[i].PlannedDepthMetres).ToList())) + " m planned; driest " + F(game[at.IndexOf(driest)]) + " m at ("
                    + probes[driest].X.ToString("0", CultureInfo.InvariantCulture) + ", " + probes[driest].Z.ToString("0", CultureInfo.InvariantCulture) + ")");
            }
            return lines;
        }

        private static string Noun(WaterBodyKind kind) => kind == WaterBodyKind.River ? "river" : kind == WaterBodyKind.Canal ? "canal" : "lake";

        private static string Percent(double share) => Math.Floor(share * 100d + 1e-9).ToString("0", CultureInfo.InvariantCulture) + "%";

        private static string F(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);

        private static double Median(List<double> values)
        {
            if (values.Count == 0) return 0d;
            double[] sorted = values.OrderBy(v => v).ToArray();
            int mid = sorted.Length / 2;
            return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2d;
        }
    }

    /// <summary>A point on a river's, creek's or canal's centre line for the water check, with the planned depth there.</summary>
    public sealed class WaterCentreProbe
    {
        public WaterCentreProbe(string feature, double x, double z, double plannedDepthMetres)
        {
            Feature = feature; X = x; Z = z; PlannedDepthMetres = plannedDepthMetres;
        }

        public string Feature { get; }

        /// <summary>CS2 metres from the map centre, east.</summary>
        public double X { get; }

        /// <summary>CS2 metres from the map centre, north.</summary>
        public double Z { get; }

        /// <summary>Planned water depth in game metres.</summary>
        public double PlannedDepthMetres { get; }
    }

    /// <summary>How much of one water feature the game holds at the end of the Import.</summary>
    public sealed class WaterCoverageResult
    {
        public WaterCoverageResult(string feature, WaterBodyKind kind, int plannedCells, int points, int wet, double medianDepth, double plannedMedianDepth,
            int outsidePoints = 0, int outsideWet = 0, int tooDeep = 0)
        {
            Feature = feature; Kind = kind; PlannedCells = plannedCells; Points = points; Wet = wet;
            MedianDepth = medianDepth; PlannedMedianDepth = plannedMedianDepth; OutsidePoints = outsidePoints; OutsideWet = outsideWet; TooDeep = tooDeep;
        }

        /// <summary>Check points where the game holds more than <see cref="WaterCoverage.MaximumExcessMetres"/> above the planned depth.</summary>
        public int TooDeep { get; }

        /// <summary>True when water stands at more than half of a lake's points outside its shore.</summary>
        public bool Spills => OutsidePoints > 0 && OutsideWet * 2 > OutsidePoints;

        /// <summary>Points on dry ground about 35 m outside a lake's shore, beyond its bank; water at them means the lake spills.</summary>
        public int OutsidePoints { get; }

        /// <summary>Outside points where the game has at least <see cref="WaterCoverage.WetDepthMetres"/>.</summary>
        public int OutsideWet { get; }

        public string Feature { get; }
        public WaterBodyKind Kind { get; }

        /// <summary>Planned water cells of the feature (7 m cells at 1:1).</summary>
        public int PlannedCells { get; }

        /// <summary>Check points read.</summary>
        public int Points { get; }

        /// <summary>Check points holding the planned water (<see cref="WaterCoverage.Holds"/>).</summary>
        public int Wet { get; }

        public double Share => Points == 0 ? 0d : Wet / (double)Points;

        /// <summary>Median game depth over the check points, metres.</summary>
        public double MedianDepth { get; }

        public double PlannedMedianDepth { get; }

        /// <summary>Built when at least 70% of the points hold the planned water; a lake that spills is approximated at best.</summary>
        public Outcome Outcome => Share >= WaterCoverage.BuiltShare ? (Spills ? Outcome.Approximated : Outcome.Built)
            : Share >= WaterCoverage.ApproximatedShare ? Outcome.Approximated : Outcome.Skipped;
    }
}
