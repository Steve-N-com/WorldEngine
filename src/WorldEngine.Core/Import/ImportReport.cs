using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace WorldEngine.Core.Import
{
    /// <summary>How one source feature ended up.</summary>
    public enum Outcome
    {
        Built,
        Approximated,
        Forced,
        Skipped
    }

    /// <summary>
    /// One source feature's outcome, with the reason when it was not simply built; or a summary of
    /// several features with the same outcome and reason (<see cref="Count"/> above 1).
    /// </summary>
    public sealed class ReportEntry
    {
        /// <param name="count">How many source features this entry stands for; 1 for a single feature.</param>
        public ReportEntry(Outcome outcome, string feature, string reason, int count = 1)
        {
            if (count < 1) throw new ArgumentOutOfRangeException(nameof(count), "A report entry stands for at least one feature.");
            Outcome = outcome;
            Feature = feature ?? string.Empty;
            Reason = reason ?? string.Empty;
            Count = count;
        }

        public Outcome Outcome { get; }
        public string Feature { get; }
        public string Reason { get; }

        /// <summary>How many source features this entry stands for.</summary>
        public int Count { get; }
    }

    /// <summary>The outcomes for one Layer.</summary>
    public sealed class LayerReport
    {
        /// <param name="notes">Facts about the Layer as a whole that are not one feature's outcome, for example how many road ends refusals left open.</param>
        public LayerReport(Layer layer, IEnumerable<ReportEntry> entries, IEnumerable<string>? notes = null)
        {
            Layer = layer;
            Entries = (entries ?? throw new ArgumentNullException(nameof(entries))).ToArray();
            Notes = notes?.Where(n => !string.IsNullOrWhiteSpace(n)).ToArray() ?? Array.Empty<string>();
        }

        public Layer Layer { get; }
        public IReadOnlyList<ReportEntry> Entries { get; }

        /// <summary>Whole-Layer facts shown under the counts; they count no feature.</summary>
        public IReadOnlyList<string> Notes { get; }
        public int Built => Count(Outcome.Built);
        public int Approximated => Count(Outcome.Approximated);
        public int Forced => Count(Outcome.Forced);
        public int Skipped => Count(Outcome.Skipped);

        private int Count(Outcome outcome) => Entries.Where(e => e.Outcome == outcome).Sum(e => e.Count);
    }

    /// <summary>What an Import built, approximated, forced and skipped, per Layer.</summary>
    public sealed class ImportReport
    {
        private ImportPlanningTiming? _planningTiming;
        private IReadOnlyDictionary<Layer, TimeSpan>? _applyTiming;
        private TimeSpan _totalTime;

        public ImportReport(IEnumerable<LayerReport> layers)
        {
            Layers = (layers ?? throw new ArgumentNullException(nameof(layers))).ToArray();
        }

        public IReadOnlyList<LayerReport> Layers { get; }

        public ImportReport WithTiming(ImportPlanningTiming planning, IReadOnlyDictionary<Layer, TimeSpan> apply, TimeSpan total) =>
            new ImportReport(Layers) { _planningTiming = planning, _applyTiming = apply.ToDictionary(p => p.Key, p => p.Value), _totalTime = total };

        /// <summary>
        /// The report after a Layer failed while the Mod applied it: everything that Layer planned
        /// to place is skipped with the given reason.
        /// </summary>
        public ImportReport WithLayerNotApplied(Layer layer, string reason)
        {
            return new ImportReport(Layers.Select(l => l.Layer != layer ? l : new LayerReport(layer, l.Entries.Select(e =>
                e.Outcome == Outcome.Skipped ? e : new ReportEntry(Outcome.Skipped, e.Feature, "could not be applied to the map: " + reason, e.Count)), l.Notes)));
        }

        /// <summary>
        /// The report after one feature of a Layer could not be applied to the map while the rest
        /// of the Layer was: that feature is skipped with the given reason.
        /// </summary>
        public ImportReport WithFeatureNotApplied(Layer layer, string feature, string reason)
        {
            return new ImportReport(Layers.Select(l => l.Layer != layer ? l : new LayerReport(layer, l.Entries.Select(e =>
                e.Outcome == Outcome.Skipped || e.Feature != feature ? e : new ReportEntry(Outcome.Skipped, e.Feature, "could not be applied to the map: " + reason, e.Count)), l.Notes)));
        }

        /// <summary>The report with one more whole-Layer fact, for example what the Mod read back from the game.</summary>
        public ImportReport WithNote(Layer layer, string note) => WithNotes(layer, new[] { note });

        public ImportReport WithNotes(Layer layer, IEnumerable<string> notes)
        {
            return new ImportReport(Layers.Select(l => l.Layer != layer ? l : new LayerReport(layer, l.Entries, l.Notes.Concat(notes))));
        }

        /// <summary>Replaces a planned feature's outcome with what the Mod read back.</summary>
        public ImportReport WithFeatureOutcome(Layer layer, ReportEntry entry)
        {
            return new ImportReport(Layers.Select(l => l.Layer != layer ? l : new LayerReport(layer,
                l.Entries.Select(e => e.Feature == entry.Feature ? entry : e), l.Notes)));
        }

        /// <summary>Replaces outcomes for one applied Layer, retaining its other entries and notes.</summary>
        public ImportReport WithFeatureOutcomes(Layer layer, IReadOnlyDictionary<string, ReportEntry> outcomes) =>
            new ImportReport(Layers.Select(l => l.Layer != layer ? l : new LayerReport(layer,
                l.Entries.Select(e => outcomes.TryGetValue(e.Feature, out ReportEntry? applied) ? applied : e), l.Notes)));

        /// <summary>The report as plain text for the panel and the log.</summary>
        public string ToText() => Text(int.MaxValue);

        /// <summary>
        /// The report shortened for the panel: each Layer's counts and only the first
        /// <paramref name="entriesPerOutcome"/> entries of each outcome, with how many more the
        /// saved report lists. A report with no more entries than that reads as <see cref="ToText"/>.
        /// </summary>
        public string ToSummaryText(int entriesPerOutcome)
        {
            if (entriesPerOutcome < 0) throw new ArgumentOutOfRangeException(nameof(entriesPerOutcome));
            return Text(entriesPerOutcome);
        }

        private string Text(int entriesPerOutcome)
        {
            var text = new StringBuilder();
            foreach (LayerReport layer in Layers)
            {
                text.Append(layer.Layer).Append(": ")
                    .Append(layer.Built).Append(" built, ")
                    .Append(layer.Approximated).Append(" approximated, ")
                    .Append(layer.Forced).Append(" forced, ")
                    .Append(layer.Skipped).Append(" skipped\n");
                foreach (string note in layer.Notes)
                {
                    // The panel already shows parking totals. Keep per-way details in the saved reports.
                    if (entriesPerOutcome != int.MaxValue && note.StartsWith(ParkingAreas.LotPrefix, StringComparison.Ordinal)) continue;
                    text.Append("  Note: ").Append(note).Append('\n');
                }
                var listed = new Dictionary<Outcome, int>();
                foreach (ReportEntry entry in layer.Entries)
                {
                    listed.TryGetValue(entry.Outcome, out int n);
                    listed[entry.Outcome] = n + 1;
                    if (n >= entriesPerOutcome) continue;
                    text.Append("  ").Append(entry.Outcome).Append(' ').Append(entry.Feature);
                    if (entry.Count > 1) text.Append(" (").Append(entry.Count).Append(')');
                    if (entry.Reason.Length > 0) text.Append(": ").Append(entry.Reason);
                    text.Append('\n');
                }
                foreach (KeyValuePair<Outcome, int> pair in listed.OrderBy(p => p.Key))
                    if (pair.Value > entriesPerOutcome)
                        text.Append("  ... and ").Append(pair.Value - entriesPerOutcome).Append(" more ").Append(pair.Key).Append(" entries (see the saved report)\n");
            }
            if (_planningTiming != null)
            {
                text.Append("\nImport timing (elapsed; downloads include cache reads and can overlap planning)\n")
                    .Append("Download  ").Append(Seconds(_planningTiming.Download)).Append('\n')
                    .Append("Layer                  Planning      Apply\n");
                foreach (LayerReport layer in Layers)
                {
                    string plan = _planningTiming.Planning.TryGetValue(layer.Layer, out var p) ? Seconds(p) : "-";
                    string apply = _applyTiming!.TryGetValue(layer.Layer, out var a) ? Seconds(a) : "-";
                    text.AppendFormat(CultureInfo.InvariantCulture, "{0,-20} {1,10} {2,10}\n", layer.Layer, plan, apply);
                }
                text.Append("Total  ").Append(Seconds(_totalTime)).Append('\n');
            }
            return text.ToString();
        }

        /// <summary>The report as JSON, for the saved report file: per Layer its counts and entries.</summary>
        public string ToJson()
        {
            var json = new StringBuilder("{\"layers\":[");
            for (int i = 0; i < Layers.Count; i++)
            {
                LayerReport layer = Layers[i];
                if (i > 0) json.Append(',');
                json.Append("{\"layer\":").Append(JsonString(layer.Layer.ToString()))
                    .Append(",\"built\":").Append(layer.Built)
                    .Append(",\"approximated\":").Append(layer.Approximated)
                    .Append(",\"forced\":").Append(layer.Forced)
                    .Append(",\"skipped\":").Append(layer.Skipped);
                if (layer.Notes.Count > 0) json.Append(",\"notes\":[").Append(string.Join(",", layer.Notes.Select(JsonString))).Append(']');
                json.Append(",\"entries\":[");
                for (int j = 0; j < layer.Entries.Count; j++)
                {
                    ReportEntry entry = layer.Entries[j];
                    if (j > 0) json.Append(',');
                    json.Append("{\"outcome\":").Append(JsonString(entry.Outcome.ToString()))
                        .Append(",\"feature\":").Append(JsonString(entry.Feature))
                        .Append(",\"reason\":").Append(JsonString(entry.Reason))
                        .Append(",\"count\":").Append(entry.Count).Append('}');
                }
                json.Append("]}");
            }
            json.Append(']');
            if (_planningTiming != null)
            {
                json.Append(",\"timing\":{\"downloadSeconds\":").Append(JsonSeconds(_planningTiming.Download))
                    .Append(",\"planningSeconds\":").Append(Times(_planningTiming.Planning))
                    .Append(",\"applySeconds\":").Append(Times(_applyTiming!))
                    .Append(",\"totalSeconds\":").Append(JsonSeconds(_totalTime)).Append('}');
            }
            return json.Append('}').ToString();
        }

        private static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
        private static string JsonSeconds(TimeSpan time) => time.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        private static string Times(IReadOnlyDictionary<Layer, TimeSpan> times) =>
            "{" + string.Join(",", times.OrderBy(p => p.Key).Select(p => JsonString(p.Key.ToString()) + ":" + JsonSeconds(p.Value))) + "}";

        private static string JsonString(string value) => JsonText.Quote(value);
    }

    /// <summary>The result of planning an Import.</summary>
    public sealed class ImportResult
    {
        public ImportResult(ImportPlan plan, ImportReport report)
        {
            Plan = plan ?? throw new ArgumentNullException(nameof(plan));
            Report = report ?? throw new ArgumentNullException(nameof(report));
        }

        public ImportPlan Plan { get; }
        public ImportReport Report { get; }
        public ImportPlanningTiming? Timing { get; internal set; }
    }
}
