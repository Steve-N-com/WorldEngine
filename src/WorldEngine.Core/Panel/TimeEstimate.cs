using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using WorldEngine.Core.Import;

namespace WorldEngine.Core.Panel
{
    /// <summary>
    /// The work an Import has to do, counted as the time estimate (ticket #93) counts it: road, path
    /// and track pieces handed to the game, and trees. Known from the real plan once planning has
    /// finished (<see cref="FromPlan"/>); before the start guessed from the place check (<see cref="FromCheck"/>).
    /// </summary>
    public sealed class WorkUnits
    {
        /// <summary>
        /// Road pieces an Import plans per kilometre of road the place check measured: San Francisco
        /// at Everything 2261 km gave 31243 pieces (13.8), Yosemite 55.9 km gave 840 (15.0). Long rural
        /// roads are split into pieces of at most 200 m, so length predicts better than a count.
        /// </summary>
        public const double RoadPiecesPerKilometre = 14.5;

        /// <summary>Path pieces per road piece before the plan: San Francisco 0.60 at 100% and 120% (Yosemite's trails give 8; the plan replaces the guess).</summary>
        public const double PathPiecesPerRoadPiece = 0.6;

        /// <summary>Track pieces per road piece before the plan: San Francisco 0.027 (830 of 31243) and 0.030 (682 of 22726).</summary>
        public const double TrackPiecesPerRoadPiece = 0.027;

        /// <summary>Trees per square kilometre of the real-world area before the plan: San Francisco 300, Monaco 1700, Yosemite 2050.</summary>
        public const double TreesPerSquareKilometre = 1000;

        public WorkUnits(double roadPieces, double pathPieces, double trackPieces, double trees)
        {
            RoadPieces = Math.Max(0d, roadPieces); PathPieces = Math.Max(0d, pathPieces);
            TrackPieces = Math.Max(0d, trackPieces); Trees = Math.Max(0d, trees);
        }

        public double RoadPieces { get; }
        public double PathPieces { get; }
        public double TrackPieces { get; }
        public double Trees { get; }

        /// <summary>The work of a plan: its road, path and track submissions and its trees.</summary>
        public static WorkUnits FromPlan(ImportPlan plan)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            return new WorkUnits(plan.Roads?.Submissions.Count ?? 0, plan.Paths?.Network.Submissions.Count ?? 0,
                plan.Rail?.Tracks.Submissions.Count ?? 0, plan.Trees?.Count ?? 0);
        }

        /// <summary>
        /// The work guessed from a place check (the roads of the 1:1 area at the Detail level it was
        /// made for) at a Scale: the roads of the smaller area the Scale shows, the other Layers by
        /// ratio to them or to the area. Null when the check measured no road.
        /// </summary>
        public static WorkUnits? FromCheck(PlaceCheck? check, int scalePercent, double mapSizeMetres)
        {
            if (check == null || check.RoadMetres <= 0d || scalePercent <= 0 || mapSizeMetres <= 0d) return null;
            double scale = scalePercent / 100d;
            double roads = check.RoadMetres / 1000d * ScaleAdvice.AreaShare(scale) * RoadPiecesPerKilometre;
            return FromRoadCount(roads, scale, mapSizeMetres);
        }

        /// <summary>Roads counted inside the map are already clipped to the chosen scale.</summary>
        public static WorkUnits FromRoadCount(double roads, double scale, double mapSizeMetres)
        {
            double realKilometres = mapSizeMetres / scale / 1000d;
            return new WorkUnits(roads, roads * PathPiecesPerRoadPiece, roads * TrackPiecesPerRoadPiece, realKilometres * realKilometres * TreesPerSquareKilometre);
        }
    }

    /// <summary>How long one step takes: a fixed part plus seconds per work unit.</summary>
    public sealed class StepRate
    {
        public StepRate(double fixedSeconds, double secondsPerUnit)
        {
            FixedSeconds = Math.Max(0d, fixedSeconds); SecondsPerUnit = Math.Max(0d, secondsPerUnit);
        }

        public double FixedSeconds { get; }
        public double SecondsPerUnit { get; }
    }

    /// <summary>
    /// The rate of every step of an Import on this machine (ticket #93): time per step = its work
    /// units x seconds per unit, plus a fixed part. Starts from <see cref="Defaults"/>, measured on our
    /// runs; after each finished Import the machine's measured rates are blended in (<see cref="Learn"/>)
    /// and kept in a small file in the mod's data folder (<see cref="ToText"/>, <see cref="Parse"/>).
    /// Nothing is sent anywhere.
    /// </summary>
    public sealed class ImportRates
    {
        public const string FileName = "time-rates.txt";
        public const string Format = "worldengine-time-rates/1";

        /// <summary>A finished Import's measured rate counts this much, the rates before it the rest.</summary>
        public const double RecentWeight = 0.6;

        /// <summary>A measured rate is first kept within this factor of the rate before it, so one odd run cannot swing the estimate.</summary>
        public const double MaximumSwing = 3d;

        /// <summary>
        /// Defaults from three finished Imports on the development machine at Everything, every Layer
        /// (game 1.6.4f1, 2026-11-27/28; step times from the Import log and the report's timing table):
        /// San Francisco 1:1 (37.7749, -122.4194): 31243 road, 18720 path and 830 track pieces, 61406
        /// trees; planning 244 s, roads 896 s, paths 403 s, rail 59 s, traffic control 137 s, upgrades
        /// 64 s, names 9.9 s, natural resources 11.5 s, water check 14 s, road check 150 s; 1998 s in all.
        /// San Francisco 120% (37.787936, -122.40752): 22726 road, 13477 path, 682 track pieces, 47292
        /// trees; planning 114 s, roads 506 s, paths 166 s, rail 38 s, traffic control 100 s, upgrades
        /// 25 s, names 6.5 s, water check 8.3 s, road check 84 s; 1058 s in all.
        /// Yosemite 1:1 (37.743769, -119.532378): 840 road, 6812 path, 0 track pieces, 422056 trees;
        /// planning 31 s (73 s with fresh downloads), roads 16.7 s, paths 19.9 s, trees 11.6 s, names
        /// 2.2 s, natural resources 4.1 s, water check 5.8 s; 96 s in all (136 s with fresh downloads).
        /// Road names, natural resources and the water check run a fixed number of frames, so they
        /// grow with the map's frame time, here counted per road piece. Paths cost per path piece and
        /// per road piece they may join (<see cref="Units"/>): one rate per path piece alone was 2.9 ms
        /// in Yosemite and 12 to 21 ms in San Francisco.
        /// </summary>
        public static readonly ImportRates Defaults = new ImportRates(new Dictionary<ImportStep, StepRate>
        {
            [ImportStep.Planning] = new StepRate(25, 0.0055),
            [ImportStep.Terrain] = new StepRate(0.1, 0),
            [ImportStep.Water] = new StepRate(0.1, 0),
            [ImportStep.Ground] = new StepRate(0.3, 0),
            [ImportStep.Roads] = new StepRate(1, 0.025),
            [ImportStep.Roundabouts] = new StepRate(0.1, 0.00003),
            [ImportStep.CulDeSacs] = new StepRate(0.2, 0.0001),
            [ImportStep.Rail] = new StepRate(0, 0.06),
            [ImportStep.Paths] = new StepRate(0, 0.0022),
            [ImportStep.TrafficControl] = new StepRate(0.5, 0.0044),
            [ImportStep.OutsideConnections] = new StepRate(0.5, 0.00003),
            [ImportStep.RoadUpgrades] = new StepRate(0, 0.0015),
            [ImportStep.RoadNames] = new StepRate(2, 0.00025),
            [ImportStep.Trees] = new StepRate(0.1, 0.000025),
            [ImportStep.NaturalResources] = new StepRate(4, 0.0002),
            [ImportStep.Climate] = new StepRate(0.5, 0),
            [ImportStep.Parking] = new StepRate(35, 0.003),
            [ImportStep.Fences] = new StepRate(2, 0),
            [ImportStep.TransitStops] = new StepRate(2, 0),
            [ImportStep.WaterCheck] = new StepRate(6, 0.00025),
            [ImportStep.RoadCheck] = new StepRate(0.5, 0.0042),
        });

        /// <summary>
        /// A step's seconds per piece grow with the size of the map: every frame is longer on a
        /// fuller map and a dense city has more refused roads to try again. Measured 2026-11-30 on
        /// the development machine (build 92737b18, Everything): the Roads step took 6 ms a road
        /// piece in Queenstown (6855 pieces), 24 ms in San Francisco (29460) and 28 ms in Paris
        /// (about 46000); traffic control 0.6, 2.6 and 4.6 ms; paths 1.0, 2.3 and 8.0 ms a unit.
        /// One rate for every size made a town's Import teach the next city's estimate (San
        /// Francisco was estimated at 15 minutes after two Queenstown runs and took 23). So there
        /// are three sets of rates, each learnt only from Imports of its own size, and an Import
        /// between two sizes is estimated between their rates (<see cref="Weights"/>).
        /// </summary>
        public enum MapSize { Small, City, Large }

        /// <summary>Road pieces up to which a map is small, from which it is fully a city, up to which it is, and from which it is large.</summary>
        public const double SmallUpTo = 8000d, CityFrom = 15000d, CityUpTo = 35000d, LargeFrom = 45000d;

        /// <summary>
        /// The small-map rates: Queenstown 1:1 (2026-11-30: 6855 road and 6943 path pieces, 1075739
        /// trees; planning 30 s, roads 57 s, paths 43 s, traffic control 4.4 s, names 2.7 s, trees
        /// 67 s, natural resources 5.1 s, water check 13 s, road check 15.5 s; 242 s in all) and
        /// Yosemite (see <see cref="Defaults"/>). Roads and paths wait 15 s from their start for
        /// the water before their second pass (the Mod's RoadSubmissionSystem.RetryDelaySeconds),
        /// which is most of a small map's fixed part.
        /// </summary>
        private static readonly IReadOnlyDictionary<ImportStep, StepRate> SmallDefaults = new Dictionary<ImportStep, StepRate>
        {
            [ImportStep.Planning] = new StepRate(25, 0.0007),
            [ImportStep.Roads] = new StepRate(15, 0.006),
            [ImportStep.Paths] = new StepRate(10, 0.0012),
            [ImportStep.TrafficControl] = new StepRate(0.5, 0.0006),
            [ImportStep.RoadUpgrades] = new StepRate(0, 0.0002),
            [ImportStep.RoadNames] = new StepRate(2, 0.0001),
            [ImportStep.Trees] = new StepRate(0.1, 0.00005),
            [ImportStep.NaturalResources] = new StepRate(4, 0.00015),
            [ImportStep.WaterCheck] = new StepRate(6, 0.001),
            [ImportStep.RoadCheck] = new StepRate(0.5, 0.0022),
        };

        /// <summary>
        /// The large-map rates: Paris 1:1 (2026-11-30, build 2435a232: about 45800 road, 43000 path
        /// and 5460 track pieces; planning 461 s, roads 1271 s, rail 286 s, paths 1449 s, traffic
        /// control 212 s, upgrades 185 s, names 12.8 s, natural resources 12.3 s, water check 15 s,
        /// road check 249 s; 4192 s in all).
        /// </summary>
        private static readonly IReadOnlyDictionary<ImportStep, StepRate> LargeDefaults = new Dictionary<ImportStep, StepRate>
        {
            [ImportStep.Planning] = new StepRate(25, 0.0095),
            [ImportStep.Roads] = new StepRate(1, 0.0277),
            [ImportStep.Rail] = new StepRate(0, 0.052),
            [ImportStep.Paths] = new StepRate(0, 0.008),
            [ImportStep.TrafficControl] = new StepRate(0.5, 0.0046),
            [ImportStep.RoadUpgrades] = new StepRate(0, 0.004),
            [ImportStep.RoadCheck] = new StepRate(0.5, 0.0054),
        };

        /// <summary>Road pieces a path piece may join, in a Paths step's work units.</summary>
        public const double RoadPiecesPerPathUnit = 3d;

        // The city rates, and what the small and the large maps' rates differ in (learnt or default).
        private readonly IReadOnlyDictionary<ImportStep, StepRate> _rates, _small, _large;

        private ImportRates(IReadOnlyDictionary<ImportStep, StepRate> rates, IReadOnlyDictionary<ImportStep, StepRate>? small = null,
            IReadOnlyDictionary<ImportStep, StepRate>? large = null)
        {
            _rates = rates;
            _small = small ?? new Dictionary<ImportStep, StepRate>();
            _large = large ?? new Dictionary<ImportStep, StepRate>();
        }

        /// <summary>A step's rate on a city-sized map.</summary>
        public StepRate this[ImportStep step] => _rates.TryGetValue(step, out StepRate? rate) ? rate : Defaults._rates[step];

        /// <summary>A step's rate on a map of this size: learnt for the size, else the size's default, else the city's.</summary>
        public StepRate For(MapSize size, ImportStep step)
        {
            if (size == MapSize.City) return this[step];
            IReadOnlyDictionary<ImportStep, StepRate> learnt = size == MapSize.Small ? _small : _large, defaults = size == MapSize.Small ? SmallDefaults : LargeDefaults;
            return learnt.TryGetValue(step, out StepRate? rate) || defaults.TryGetValue(step, out rate) ? rate : Defaults._rates[step];
        }

        /// <summary>The size a finished Import of this work teaches: the nearest one.</summary>
        public static MapSize SizeOf(WorkUnits work) =>
            work.RoadPieces < (SmallUpTo + CityFrom) / 2d ? MapSize.Small : work.RoadPieces > (CityUpTo + LargeFrom) / 2d ? MapSize.Large : MapSize.City;

        /// <summary>How much each size's rates count for this work: one size, or two neighbours by the road pieces between them.</summary>
        public static (double Small, double City, double Large) Weights(WorkUnits work)
        {
            double pieces = work.RoadPieces;
            if (pieces <= SmallUpTo) return (1d, 0d, 0d);
            if (pieces < CityFrom) { double city = (pieces - SmallUpTo) / (CityFrom - SmallUpTo); return (1d - city, city, 0d); }
            if (pieces <= CityUpTo) return (0d, 1d, 0d);
            if (pieces < LargeFrom) { double large = (pieces - CityUpTo) / (LargeFrom - CityUpTo); return (0d, 1d - large, large); }
            return (0d, 0d, 1d);
        }

        /// <summary>
        /// A step's work units: road pieces for planning and every step that works on the roads (and
        /// for the steps that run a fixed number of frames), track pieces for rail, path pieces plus
        /// three per road piece for paths (none without paths), trees for trees; none for the steps
        /// that only have a fixed part.
        /// </summary>
        public static double Units(ImportStep step, WorkUnits work) => step switch
        {
            ImportStep.Terrain or ImportStep.Water or ImportStep.Ground or ImportStep.Climate or ImportStep.Fences or ImportStep.TransitStops => 0d,
            ImportStep.Rail => work.TrackPieces,
            ImportStep.Paths => work.PathPieces > 0d ? work.PathPieces + RoadPiecesPerPathUnit * work.RoadPieces : 0d,
            ImportStep.Trees => work.Trees,
            _ => work.RoadPieces,
        };

        /// <summary>The seconds a step takes for this work.</summary>
        public double Seconds(ImportStep step, WorkUnits work)
        {
            double units = Units(step, work);
            double At(MapSize size) { StepRate rate = For(size, step); return rate.FixedSeconds + rate.SecondsPerUnit * units; }
            (double small, double city, double large) = Weights(work);
            return (small > 0d ? small * At(MapSize.Small) : 0d) + (city > 0d ? city * At(MapSize.City) : 0d) + (large > 0d ? large * At(MapSize.Large) : 0d);
        }

        /// <summary>
        /// These rates with a finished Import's measured step times blended in: a step with work units
        /// learns its seconds per unit (when it had enough units to measure), a step with only a fixed
        /// part learns that. Each measurement is kept within <see cref="MaximumSwing"/> of the rate
        /// before it, then counts <see cref="RecentWeight"/>.
        /// </summary>
        public ImportRates Learn(IReadOnlyDictionary<ImportStep, double> measuredSeconds, WorkUnits work)
        {
            if (measuredSeconds == null) throw new ArgumentNullException(nameof(measuredSeconds));
            if (work == null) throw new ArgumentNullException(nameof(work));
            MapSize size = SizeOf(work);
            var rates = ((ImportStep[])Enum.GetValues(typeof(ImportStep))).ToDictionary(s => s, s => For(size, s));
            foreach (KeyValuePair<ImportStep, double> measured in measuredSeconds)
            {
                if (double.IsNaN(measured.Value) || double.IsInfinity(measured.Value) || measured.Value < 0d) continue;
                StepRate old = For(size, measured.Key);
                if (old.SecondsPerUnit > 0d)
                {
                    double units = Units(measured.Key, work);
                    if (units < MinimumUnits(measured.Key)) continue;
                    double perUnit = Blend(old.SecondsPerUnit, Math.Max(0d, measured.Value - old.FixedSeconds) / units);
                    rates[measured.Key] = new StepRate(old.FixedSeconds, perUnit);
                }
                else rates[measured.Key] = new StepRate(Blend(old.FixedSeconds, measured.Value), 0d);
            }
            return size == MapSize.City ? new ImportRates(rates, _small, _large)
                : size == MapSize.Small ? new ImportRates(_rates, rates, _large) : new ImportRates(_rates, _small, rates);
        }

        /// <summary>Fewer units than this measure the fixed part more than the rate.</summary>
        private static double MinimumUnits(ImportStep step) => step switch
        {
            ImportStep.Rail => 50d,
            ImportStep.Paths => 1000d,
            ImportStep.Trees => 20000d,
            _ => 200d,
        };

        private static double Blend(double old, double measured)
        {
            if (old <= 0d) return measured;
            double kept = Math.Max(old / MaximumSwing, Math.Min(old * MaximumSwing, measured));
            return RecentWeight * kept + (1d - RecentWeight) * old;
        }

        /// <summary>The rates as the file keeps them: a format line, then per step its fixed seconds and its seconds per unit.</summary>
        public string ToText()
        {
            var text = new StringBuilder()
                .Append("# World Engine: how fast this machine ran each step of an Import, learnt after each finished Import.\n")
                .Append("# Step, fixed seconds, seconds per work unit. Delete this file to start again from the defaults.\n")
                .Append("format\t").Append(Format).Append('\n');
            foreach (ImportStep step in (ImportStep[])Enum.GetValues(typeof(ImportStep)))
                text.Append(step).Append('\t').Append(Number(this[step].FixedSeconds)).Append('\t').Append(Number(this[step].SecondsPerUnit)).Append('\n');
            // Then what small and large maps have learnt, as "Small:Step" and "Large:Step" lines.
            foreach (MapSize size in new[] { MapSize.Small, MapSize.Large })
                foreach (KeyValuePair<ImportStep, StepRate> rate in (size == MapSize.Small ? _small : _large).OrderBy(r => r.Key))
                    text.Append(size).Append(':').Append(rate.Key).Append('\t').Append(Number(rate.Value.FixedSeconds)).Append('\t').Append(Number(rate.Value.SecondsPerUnit)).Append('\n');
            return text.ToString();
        }

        /// <summary>
        /// The rates a file holds; the defaults for a missing or unreadable file or another format, and
        /// for each step it does not hold or holds no valid numbers for.
        /// </summary>
        public static ImportRates Parse(string? text)
        {
            if (string.IsNullOrEmpty(text)) return Defaults;
            var rates = new Dictionary<ImportStep, StepRate>();
            var small = new Dictionary<ImportStep, StepRate>();
            var large = new Dictionary<ImportStep, StepRate>();
            bool format = false;
            foreach (string raw in text!.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#') continue;
                string[] fields = line.Split('\t');
                if (fields[0] == "format")
                {
                    if (fields.Length != 2 || fields[1] != Format) return Defaults;
                    format = true;
                    continue;
                }
                Dictionary<ImportStep, StepRate> into = rates;
                string name = fields[0];
                if (name.StartsWith("Small:", StringComparison.Ordinal)) { into = small; name = name.Substring(6); }
                else if (name.StartsWith("Large:", StringComparison.Ordinal)) { into = large; name = name.Substring(6); }
                if (fields.Length != 3 || !Enum.TryParse(name, out ImportStep step) || !Enum.IsDefined(typeof(ImportStep), step)
                    || !TryNumber(fields[1], out double fixedSeconds) || !TryNumber(fields[2], out double perUnit)) continue;
                into[step] = new StepRate(fixedSeconds, perUnit);
            }
            return format ? new ImportRates(rates, small, large) : Defaults;
        }

        private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        private static bool TryNumber(string text, out double value) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && !double.IsNaN(value) && !double.IsInfinity(value) && value >= 0d;
    }

    /// <summary>
    /// When each step of the running Import began and how long the finished ones took. The Mod tells
    /// it the current step every frame; a step that planned nothing and was passed over has no time.
    /// </summary>
    public sealed class StepTimes
    {
        private readonly Dictionary<ImportStep, double> _finished = new Dictionary<ImportStep, double>();
        private bool _started;

        /// <summary>The seconds each finished step took.</summary>
        public IReadOnlyDictionary<ImportStep, double> Finished => _finished;

        public ImportStep Current { get; private set; }

        /// <summary>When the current step began, from the Import's start.</summary>
        public TimeSpan CurrentStart { get; private set; }

        /// <summary>The Import is on <paramref name="step"/> at <paramref name="elapsed"/>; a change of step ends the one before.</summary>
        public void Observe(ImportStep step, TimeSpan elapsed)
        {
            if (_started && step == Current) return;
            if (_started) _finished[Current] = Math.Max(0d, (elapsed - CurrentStart).TotalSeconds);
            _started = true;
            Current = step;
            CurrentStart = elapsed;
        }

        /// <summary>The Import finished at <paramref name="elapsed"/>: the last step is done.</summary>
        public void Finish(TimeSpan elapsed)
        {
            if (!_started) return;
            _finished[Current] = Math.Max(0d, (elapsed - CurrentStart).TotalSeconds);
            _started = false;
        }
    }

    /// <summary>The time an Import takes before the start, and the time left while it runs (ticket #93).</summary>
    public static class TimeEstimate
    {
        /// <summary>
        /// Seconds of estimate the measured steps are weighed against: a correction needs this much
        /// finished work before it moves the estimate far, so the first short steps cannot swing it.
        /// </summary>
        public const double CorrectionPriorSeconds = 60d;

        /// <summary>The most a run may be taken to be slower than estimated (Hong Kong's paths ran five times their estimate).</summary>
        public const double MaximumCorrection = 8d;

        /// <summary>
        /// The measured step times a finished Import may teach the rates (<see cref="ImportRates.Learn"/>):
        /// only steps the Import listed, not the step of a Layer that failed (it ended early or did
        /// nothing), and not a check of built roads that stopped early.
        /// </summary>
        public static IReadOnlyDictionary<ImportStep, double> Learnable(IReadOnlyDictionary<ImportStep, double> measured,
            IReadOnlyList<ImportStep> steps, IEnumerable<LayerProblem> problems, RoadCheckResult? roadCheck)
        {
            if (measured == null) throw new ArgumentNullException(nameof(measured));
            var listed = new HashSet<ImportStep>(steps);
            var failed = new HashSet<ImportStep>(problems.Where(p => !p.Partial).Select(p => ImportSteps.Of(p.Layer)));
            return measured.Where(m => listed.Contains(m.Key) && !failed.Contains(m.Key)
                    && !(m.Key == ImportStep.RoadCheck && (roadCheck == null || roadCheck.StoppedEarly)))
                .ToDictionary(m => m.Key, m => m.Value);
        }

        /// <summary>The seconds these steps take for this work.</summary>
        public static double Seconds(IEnumerable<ImportStep> steps, WorkUnits work, ImportRates rates) =>
            steps.Sum(step => rates.Seconds(step, work));

        /// <summary>
        /// How much slower (above 1) or faster than estimated this run is going: the finished steps'
        /// actual time against their estimate, after planning (planning waits for downloads).
        /// </summary>
        public static double Correction(StepTimes times, WorkUnits work, ImportRates rates)
        {
            double actual = 0d, estimated = 0d;
            foreach (KeyValuePair<ImportStep, double> step in times.Finished)
            {
                if (step.Key == ImportStep.Planning) continue;
                actual += step.Value;
                estimated += rates.Seconds(step.Key, work);
            }
            return Math.Max(0.25d, Math.Min(MaximumCorrection, (actual + CorrectionPriorSeconds) / (estimated + CorrectionPriorSeconds)));
        }

        /// <summary>A step's own pace is believed in full once it reports this share done; before that it is blended with the estimate.</summary>
        public const double TrustedShare = 0.25;

        /// <summary>A step's own pace is not used before it has run this long.</summary>
        public const double PaceSeconds = 5d;

        /// <summary>A step that reports no share and has run past its estimate is taken to need this share of its time so far again.</summary>
        public const double OverrunShare = 0.1;

        /// <summary>
        /// Seconds left of the running Import: the rest of the current step plus the steps after it,
        /// corrected by how this run is going. Null without work to count (no place check before the
        /// plan). While the plan is worked out the work is the guess from the place check, so the
        /// number is rough.
        /// <para>The rest of the current step (decided after the runs of 2026-11-30, where the time
        /// left stood still for half an hour): by the pace the step itself shows once it reports a
        /// share done (<see cref="RestOfStep"/>), and a step that takes longer than estimated makes
        /// the steps after it longer at once, not only when it ends.</para>
        /// </summary>
        public static double? Left(IReadOnlyList<ImportStep> steps, ImportStep current, double share, TimeSpan elapsed,
            WorkUnits? work, ImportRates rates, StepTimes times)
        {
            if (work == null) return null;
            double factor = Correction(times, work, rates);
            bool planning = current == ImportStep.Planning;
            double estimate = rates.Seconds(current, work);
            double inStep = times.Current == current ? Math.Max(0d, (elapsed - times.CurrentStart).TotalSeconds) : 0d;
            double rest = RestOfStep(estimate * (planning ? 1d : factor), inStep, share);
            // Planning waits for downloads and says nothing about the map steps; any other step running long does.
            double live = planning ? factor : Math.Max(factor, Correction(times, work, rates, estimate, inStep + rest));
            return rest + steps.Where(s => s > current).Sum(s => rates.Seconds(s, work)) * live;
        }

        /// <summary>
        /// Seconds the current step still needs. With a share done: the pace it has shown (time so
        /// far for the share done), blended with the estimate until <see cref="TrustedShare"/> is
        /// done. Without one: the estimate less the time so far, and once past the estimate
        /// <see cref="OverrunShare"/> of the time so far, since it is still going.
        /// </summary>
        public static double RestOfStep(double estimate, double inStep, double share)
        {
            if (double.IsNaN(share) || share <= 0d) return Math.Max(estimate - inStep, inStep > estimate ? OverrunShare * inStep : 0d);
            share = Math.Min(1d, share);
            double byEstimate = estimate * (1d - share);
            if (inStep < PaceSeconds) return byEstimate;
            double byPace = inStep * (1d - share) / share;
            double trust = Math.Min(1d, share / TrustedShare);
            return trust * byPace + (1d - trust) * byEstimate;
        }

        /// <summary>The correction with the current step counted too: its estimate against the time it is now expected to take in all.</summary>
        private static double Correction(StepTimes times, WorkUnits work, ImportRates rates, double currentEstimate, double currentExpected)
        {
            double actual = currentExpected, estimated = currentEstimate;
            foreach (KeyValuePair<ImportStep, double> step in times.Finished)
            {
                if (step.Key == ImportStep.Planning) continue;
                actual += step.Value;
                estimated += rates.Seconds(step.Key, work);
            }
            return Math.Max(0.25d, Math.Min(MaximumCorrection, (actual + CorrectionPriorSeconds) / (estimated + CorrectionPriorSeconds)));
        }
    }
}
