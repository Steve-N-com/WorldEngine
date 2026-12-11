using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WorldEngine.Core.Tests
{
    internal static class RealismBaseline
    {
        internal static IEnumerable<string> Compare(IEnumerable<string> baselineRows, IEnumerable<string> currentRows)
        {
            var baseline = Read(baselineRows);
            var current = Read(currentRows);
            if (!Same("version"))
            {
                yield return "baseline_skipped\tscore version differs";
                yield break;
            }
            if (!Same("truth_hash"))
            {
                yield return "baseline_skipped\trecorded truth hash differs";
                yield break;
            }

            foreach (string name in baseline.Keys.Union(current.Keys))
            {
                if (name == "version" || name == "truth_hash") continue;
                string oldValue = baseline.GetValueOrDefault(name) ?? "n/a";
                string newValue = current.GetValueOrDefault(name) ?? "n/a";
                if (oldValue == newValue) continue;

                if (double.TryParse(oldValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double before) &&
                    double.TryParse(newValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double after))
                {
                    double threshold = Threshold(name, before);
                    if (Math.Round(Math.Abs(after - before), 6) > threshold)
                        yield return Change(name, oldValue, newValue, threshold.ToString("0.######", CultureInfo.InvariantCulture));
                }
                else
                {
                    yield return Change(name, oldValue, newValue, name.EndsWith(".status", StringComparison.Ordinal) ? "status" : "availability");
                }
            }

            bool Same(string key) => baseline.TryGetValue(key, out string? expected) &&
                current.TryGetValue(key, out string? actual) && expected == actual;
        }

        private static Dictionary<string, string> Read(IEnumerable<string> rows)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string row in rows)
            {
                string[] fields = row.Split('\t');
                switch (fields[0])
                {
                    case "version":
                    case "truth_hash":
                    case "place_score":
                    case "lost_edges":
                    case "drivability_lost_edges":
                    case "unexpected_joins":
                    case "lost_highway_routes":
                    case "short_road_count":
                        values.Add(fields[0], fields[1]);
                        break;
                    case "layer_score":
                        values.Add(fields[1] + ".score", fields[2]);
                        values.Add(fields[1] + ".weight", fields[3]);
                        values.Add(fields[1] + ".status", fields[4]);
                        values.Add(fields[1] + ".excused_share", fields[5]);
                        break;
                    case "layer_metric":
                        values.Add(fields[1] + "." + fields[2], fields[3]);
                        break;
                    case "motorway/trunk":
                    case "primary/secondary":
                    case "local":
                    case "paths":
                        for (int i = 0; i < RealismCommand.RoadMetrics.Count; i++)
                            values.Add(fields[0] + "." + RealismCommand.RoadMetrics[i], fields[i + 1]);
                        break;
                }
            }
            return values;
        }

        private static double Threshold(string name, double baseline)
        {
            string field = name.Substring(name.LastIndexOf('.') + 1);
            if (field == "weight") return 0;
            if (field == "score" || field == "place_score") return 1;
            if (field == "cell_metres" || field.EndsWith("_offset_m", StringComparison.Ordinal)) return 0.5;
            if (field == "recall" || field == "precision" || field == "mean_absolute_error" ||
                field == "pearson_correlation" || field == "topology_factor" || field == "scatter_retained" ||
                field.EndsWith("_share", StringComparison.Ordinal) || field.EndsWith("_fraction", StringComparison.Ordinal) ||
                field.EndsWith("_iou", StringComparison.Ordinal) || field.EndsWith("_ratio", StringComparison.Ordinal) ||
                field.EndsWith("agreement", StringComparison.Ordinal)) return 0.01;

            // The count and area thresholds grow with the benchmark while allowing one grid cell or feature of noise.
            double minimum = field.EndsWith("_m2", StringComparison.Ordinal) ? 100 : 1;
            return Math.Max(minimum, Math.Abs(baseline) * 0.05);
        }

        private static string Change(string name, string before, string after, string threshold) =>
            $"baseline_change\t{name}\t{before}\t{after}\t{threshold}";
    }
}
