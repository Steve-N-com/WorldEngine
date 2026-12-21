using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Bridges in the Roads Layer: every run of bridge pieces (OpenStreetMap bridge=*, or a road on
    /// a positive layer) between ground-level roads gets an elevation profile that clears the planned
    /// roads and water beneath it, and ramps down to the ground where it meets the surface network.
    /// The roads beneath stay at ground level and share no endpoint with the bridge. Tunnels are
    /// planned by the same machinery mirrored downward, after the bridges (<see cref="Tunnels"/>):
    /// everything below about "raised", "over" and "climb" reads "lowered", "under" and "descend".
    /// </summary>
    /// <remarks>
    /// <para>What the game does with the profile (CS2 1.6.4f1, Game.Tools.CourseSplitSystem and
    /// Game.Prefabs.NetCompositionHelpers; see the overhaul notes, roads.md): a course whose end
    /// elevations are 4 m or more keeps its road surface at or above the straight line between its two
    /// end heights (and above the terrain and any water); a crossing with an existing road is not a
    /// junction when the course's height there clears that road's height range; the road is built
    /// as a bridge with pillars where it stands 8 m or more above the ground on both sides, with
    /// retaining walls between 4 m and 8 m. So the profile is planned as straight grades between the
    /// ends of short pieces, and every requirement is met by those straight grades.</para>
    /// <para>The profile: the bridge's road surface follows the straight line between its two
    /// abutments (over a valley it spans across), raised where it must clear a road or water beneath
    /// by at most <see cref="StreetGrade"/> (<see cref="MotorwayGrade"/> on motorways) of extra height
    /// per metre. Where the bridge itself is too short to climb that high, the ramp carries on down the
    /// approach road (through ends where no other road meets) for up to <see cref="MaximumRampMetres"/>.
    /// A bridge that still cannot climb in time is left out with the reason, and the surface roads
    /// around it stay as they are.</para>
    /// <para>Stacked crossings: bridges are planned in order of their level (OpenStreetMap layer), so
    /// a layer 2 bridge is raised over the layer 1 bridge planned before it.</para>
    /// <para>Shared ramps (ticket #55 in-game fix): an approach road may carry the ramps of several
    /// bridges. When a ramp reaches a road that already carries another bridge or its ramp, the two
    /// are planned together as one group, so each approach road gets the upper envelope of what every
    /// bridge in the group needs, within the grade limits; a junction on a shared ramp stands at one
    /// height with all its arms. The two carriageways of a divided road crossing side by side (same
    /// name, parallel, within <see cref="TwinMetres"/>) are one group from the start and get one deck
    /// profile. Before the groups, each bridge is tried on its own (other bridges' roads open to its
    /// ramps), and one that cannot be planned even so is left out first, so it does not take the
    /// bridges sharing its ramps with it. After planning, a raised piece still passing over another
    /// road with less than the clearance (a road raised later under it, a crossing next to a junction)
    /// has its group planned again with that crossing counted; if that fails, the first plan stays
    /// and the report says so. A bridge is left out only when no envelope within the limits exists,
    /// its reason naming the road where the ramp ran out.</para>
    /// </remarks>
    public static class Bridges
    {
        /// <summary>
        /// The bridge's road surface above the road surface beneath: about 6 m of headroom plus the
        /// deck. It is also above the 8 m (twice NetGeometryData.m_ElevationLimit, 4 m for roads) at
        /// which the game builds a road as an elevated bridge on pillars.
        /// </summary>
        public const double RoadClearanceMetres = 8.5d;

        /// <summary>
        /// The bridge's road surface above planned water. The game itself keeps a course at least
        /// 8 m (twice the elevation limit) over water deeper than 0.2 m (CourseSplitSystem.CourseHeightData).
        /// </summary>
        public const double WaterClearanceMetres = 8.5d;

        /// <summary>Steepest extra climb per metre on motorways and other highway road types.</summary>
        public const double MotorwayGrade = 0.05d;

        /// <summary>Steepest extra climb per metre on other roads.</summary>
        public const double StreetGrade = 0.08d;

        /// <summary>Bridge pieces are cut into pieces of about this length, so the profile can bend.</summary>
        public const double DeckPieceMetres = 30d;

        /// <summary>
        /// The steepest slope the game accepts on a road without its steep-slope error: the default
        /// Game.Prefabs.NetGeometryPrefab.m_MaxSlopeSteepness (0.2), which Game.Net.ValidationHelpers
        /// compares an edge's height change over its length with (verified read-only in the installed
        /// Game.dll, 2026-11-13). A bridge or tunnel that cannot climb in time at its own grade is
        /// planned at twice its grade, then at this one, before it is left out (ticket #85); the
        /// importer switches the steep-slope error off, so a steeper piece is built and reported forced.
        /// </summary>
        public const double GameSteepestGrade = 0.2d;

        /// <summary>Start of the note on a road planned steeper than its grade so its bridge or tunnel could be built.</summary>
        public const string SteeperReason = "planned steeper than its usual grade so the";

        /// <summary>The longest ramp down an approach road, from the bridge's end.</summary>
        public const double MaximumRampMetres = 400d;

        /// <summary>Start of the reason for a bridge that cannot climb high enough in time.</summary>
        public const string TooSteepReason = "the bridge was not built: too steep";

        /// <summary>The report note on an approach road raised on the ramp up to a bridge.</summary>
        public const string RampReason = "raised on the ramp up to a bridge";

        private const double SampleMetres = 2d;
        private const double GroundSampleMetres = 4d;
        private const double ToleranceMetres = 0.05d;
        private const double WidthMarginMetres = 0.5d;
        // Roads meeting the bridge at a junction run alongside it near the junction; that is not a crossing.
        private const double JunctionKeepOutMetres = 25d;
        private const double CellMetres = 32d;
        private const int MaximumRounds = 8;
        // What the last round may still lack: the planned clearance (8.5 m) keeps this over the
        // about 8 m the game refused below in SF (import 2026-11-12), the tunnel depth (12.5 m) over
        // the game's 12 m tunnel elevation.
        private const double SettleMetres = 0.5d;
        private const int RepairRounds = 2;
        /// <summary>
        /// Ticket-128: what a crossing found too low after planning needs at least when the planned
        /// clearance (or tunnel depth) cannot be had within the grade limits: the game's own clearance
        /// for a road over a road (7 m: a lower road's surface range reaches 5 m up, a deck's 2 m down;
        /// Game.Net.ValidationHelpers) plus the half metre the game itself adds when it lifts a course
        /// over an edge (Game.Tools.CourseSplitSystem.ApplyLimitRange). Below about 3.5 m the game
        /// joins the two into one junction instead (CourseSplitSystem.IsOver / IsUnder).
        /// </summary>
        public const double GameClearanceMetres = Clearance.UnknownNeedMetres + SettleMetres;
        /// <summary>The report's words for a crossing left under <see cref="GameClearanceMetres"/> (ticket-128).</summary>
        public const string LowerThanGameReason = "less than the game's clearance";
        private const int MaximumExtensions = 2000;
        // Dead ends this close to the map's edge are where a road runs off the map, not dead ends.
        private const double DeadEndEdgeMetres = 50d;
        // The longest a deck piece is left uncut where another deck splits from it (ticket #87).
        private const double MaximumKeepMetres = 160d;
        // Carriageways of a divided road: centrelines within this distance, parallel, straight across.
        internal const double TwinMetres = 40d;
        private const double TwinParallel = 0.9d;
        private const double TwinAcross = 0.5d;

        /// <summary>
        /// Plans the grade separation of the Roads Layer: bridges first (positive levels), then
        /// tunnels (negative levels) with the same machinery mirrored downward (<see cref="Tunnels"/>).
        /// Each pass leaves the other's pieces where they are: a bridge's ramp never runs down a tunnel
        /// or its ramp, and a tunnel's ramp never down a bridge or its ramp.
        /// </summary>
        /// <param name="levels">The level of each bridge (above 0) and tunnel (below 0) by source id.</param>
        /// <param name="beneath">Ground-level pieces of another network planned before (the roads, for the Rail
        /// Layer): cleared like the plan's own ground pieces, never moved, and not returned.</param>
        /// <param name="rules">The clearances, depths and grade to plan with; the roads' own when null.</param>
        internal static RoadsPlan Plan(RoadsPlan plan, IReadOnlyDictionary<string, int> levels, RoadCatalogue catalogue,
            Func<double, double, double>? ground, WaterPlan? water, List<ReportEntry> report, IProgress<string>? progress,
            IReadOnlyList<RoadSubmission>? beneath = null, GradeRules? rules = null, double mapSizeMetres = 0,
            ISet<string>? motorwayMainlines = null, ISet<string>? explicitTunnels = null)
        {
            GradeRules r = rules ?? GradeRules.Roads;
            // Ticket #87: a raised (lowered) piece ending where nothing else joins comes back to the
            // ground there, inside the map (a road running off the map ends where the map ends).
            double endsWithin = mapSizeMetres > 0 ? mapSizeMetres / 2 - DeadEndEdgeMetres : 0d;
            IReadOnlyList<RoadSubmission> others = beneath ?? Array.Empty<RoadSubmission>();
            var other = new HashSet<RoadSubmission>(others);
            var up = levels.Where(p => p.Value > 0).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            var down = levels.Where(p => p.Value < 0).ToDictionary(p => p.Key, p => -p.Value, StringComparer.Ordinal);
            Func<double, double, double> g = ground ?? ((x, z) => 0d);
            // Ticket-121 (SF's I-280 link 309010737 left 3.1 m up at the portal of its tunnel 309010731,
            // which was then left out): when a tunnel is left out where a bridge's piece ends raised at its
            // portal, the bridges are planned again with that portal as an ordinary end (a dead end comes
            // down to the ground), and the tunnels after them (with the portal at the ground, the tunnel
            // may now fit). The planning writes heights onto the plan's own pieces: put back first.
            var saved = Save(plan.Submissions);
            ReportEntry[] before = report.ToArray();
            var released = new HashSet<string>(StringComparer.Ordinal);
            RoadsPlan result = Attempt(plan, released, out HashSet<string> dangling);
            if (dangling.Count == 0) return result;
            var first = Save(result.Submissions);
            ReportEntry[] firstReport = report.ToArray();
            void PutBack((RoadSubmission s, int Level, double StartElevationMetres, double EndElevationMetres,
                double StartHeightMetres, double EndHeightMetres, IReadOnlyList<RoadCrossing> Crossings, string? LeftOut)[] state, ReportEntry[] entries)
            {
                report.Clear();
                report.AddRange(entries);
                foreach (var p in state)
                {
                    p.s.Level = p.Level; p.s.StartElevationMetres = p.StartElevationMetres; p.s.EndElevationMetres = p.EndElevationMetres;
                    p.s.StartHeightMetres = p.StartHeightMetres; p.s.EndHeightMetres = p.EndHeightMetres; p.s.Crossings = p.Crossings;
                    if (p.s.UnmappedCrossing != null) p.s.UnmappedCrossing.LeftOut = p.LeftOut;
                }
            }
            int forced = report.Count(e => e.Outcome == Outcome.Forced);
            PutBack(saved, before);
            progress?.Report(r.Title + ": planning the bridges again with " + dangling.Count.ToString(CultureInfo.InvariantCulture) + " portal(s) of tunnels left out as ordinary road ends");
            RoadsPlan again = Attempt(plan, dangling, out _);
            // Not at the cost of roads planned steeper than the game allows (the first plan is kept then).
            if (again.BridgesSkipped <= result.BridgesSkipped && again.TunnelsSkipped <= result.TunnelsSkipped
                && report.Count(e => e.Outcome == Outcome.Forced) <= forced) return again;
            PutBack(saved, before);
            PutBack(first, firstReport);
            return result;

            static (RoadSubmission s, int Level, double StartElevationMetres, double EndElevationMetres,
                double StartHeightMetres, double EndHeightMetres, IReadOnlyList<RoadCrossing> Crossings, string? LeftOut)[]
                Save(IEnumerable<RoadSubmission> pieces) => pieces.Select(s => (s, s.Level, s.StartElevationMetres, s.EndElevationMetres,
                    s.StartHeightMetres, s.EndHeightMetres, s.Crossings, s.UnmappedCrossing?.LeftOut)).ToArray();

            RoadsPlan Attempt(RoadsPlan plan, HashSet<string> released, out HashSet<string> dangling)
            {
            dangling = new HashSet<string>(StringComparer.Ordinal);
            IReadOnlyList<RoadSubmission> pieces = plan.Submissions;
            int bridges = plan.BridgesPlanned, bridgesSkipped = plan.BridgesSkipped, tunnels = plan.TunnelsPlanned, tunnelsSkipped = plan.TunnelsSkipped;
            bool changed = false;
            var portals = new HashSet<string>(StringComparer.Ordinal);
            if (pieces.Any(s => up.ContainsKey(s.SourceId) || s.UnmappedCrossing != null))
            {
                // The bridges are planned as before there were tunnels: a bridge reaching a tunnel
                // portal ends where it is (the tunnel then cannot ramp down along it and is left out
                // with that reason), so planning the tunnels never costs a bridge.
                RoadSubmission[] tubes = pieces.Where(s => down.ContainsKey(s.SourceId)).ToArray();
                // A bridge's end at a tunnel portal is not a dead end: the tunnel joins it there.
                portals.UnionWith(tubes.SelectMany(s => new[] { s.StartEndpoint, s.EndEndpoint }).Where(id => !released.Contains(id)));
                Work work;
                using (PlanTiming.Time(r.Title, "bridges: pieces and grid"))
                    work = new Work(false, pieces.Where(s => !down.ContainsKey(s.SourceId)).Concat(others).ToArray(), up, s => false, catalogue, g, water, r, other, endsWithin, portals,
                        motorwayMainlines: motorwayMainlines);
                work.Solve();
                work.UpdateReport(report);
                progress?.Report(r.Title + ": raised " + work.Planned.ToString(CultureInfo.InvariantCulture) + " bridges over what they cross, left out "
                    + work.Skipped.ToString(CultureInfo.InvariantCulture) + " that could not climb in time; " + work.Ramps.ToString(CultureInfo.InvariantCulture) + " approach pieces raised on ramps");
                pieces = work.Submissions().Where(s => !other.Contains(s)).Concat(tubes).ToArray();
                bridges = work.Planned; bridgesSkipped = work.Skipped; changed = true;
            }
            if (pieces.Any(s => down.ContainsKey(s.SourceId)))
            {
                Work work;
                // Ticket-121: a bridge's ramp (a ground road raised towards the bridge, passing over
                // nothing) may carry a tunnel's portal ramp instead, from the bridge's height at its far end.
                Func<RoadSubmission, bool> absorbable = s => s.Level > 0 && !up.ContainsKey(s.SourceId) && s.UnmappedCrossing == null && s.Crossings.Count == 0 && !other.Contains(s);
                using (PlanTiming.Time(r.Title, "tunnels: pieces and grid"))
                    work = new Work(true, pieces.Concat(others).ToArray(), down, s => s.Level > 0, catalogue, g, water, r, other, endsWithin, null, absorbable, explicitTunnels: explicitTunnels);
                work.Solve();
                work.UpdateReport(report);
                progress?.Report(r.Title + ": lowered " + work.Planned.ToString(CultureInfo.InvariantCulture) + " tunnels under what they pass beneath, left out "
                    + work.Skipped.ToString(CultureInfo.InvariantCulture) + " that could not descend in time; " + work.Ramps.ToString(CultureInfo.InvariantCulture) + " approach pieces lowered on portal ramps");
                pieces = work.Submissions().Where(s => !other.Contains(s)).ToList();
                tunnels = work.Planned; tunnelsSkipped = work.Skipped; changed = true;
                // Portals of tunnels left out where a bridge's piece now ends in the air.
                var raised = new HashSet<string>(pieces.Where(s => s.Level > 0).SelectMany(s => new[] { (s.StartEndpoint, s.StartElevationMetres), (s.EndEndpoint, s.EndElevationMetres) })
                    .Where(e => e.Item2 > 0.5).Select(e => e.Item1), StringComparer.Ordinal);
                foreach (string id in work.LeftOutEnds()) if (portals.Contains(id) && raised.Contains(id)) dangling.Add(id);
            }
            return changed ? new RoadsPlan(pieces, plan.JunctionsMerged, plan.DividedRoadsMerged, plan.DividedRoadsLeft, bridges, bridgesSkipped, tunnels, tunnelsSkipped) : plan;
            }
        }

        // A bridge's (tunnel's) level by its source road; a road's stretch over a creek, river or canal
        // without a mapped bridge is a bridge on level 1 (ticket #99, WaterCrossings), never a tunnel.
        private static bool TryLevel(IReadOnlyDictionary<string, int> levels, RoadSubmission s, bool down, out int level)
        {
            if (levels.TryGetValue(s.SourceId, out level)) return true;
            level = 1;
            return !down && s.UnmappedCrossing != null;
        }

        // A run left out: the reason its pieces' roads get. A stretch over water without a mapped
        // bridge says so, and that it stays left out as before because no bridge fits.
        private static string FailedReason(RoadSubmission s, string why)
        {
            if (s.UnmappedCrossing == null) return why;
            s.UnmappedCrossing.LeftOut = why;
            return s.UnmappedCrossing.LeftOutReason(why);
        }

        private sealed class Item
        {
            public Item(RoadSubmission road, int order, int sub, int level, RoadType? type, bool isFixed = false, double? grade = null, bool anchored = false, double? steepest = null)
            {
                Road = road; Order = order; Sub = sub; SourceLevel = level; Fixed = isFixed; Anchored = anchored;
                HalfWidth = (type?.WidthMeters ?? 16d) / 2d;
                BaseGrade = grade ?? (type != null && type.Highway ? MotorwayGrade : StreetGrade);
                Steepest = steepest ?? BaseGrade;
            }

            public RoadSubmission Road { get; }
            public int Order { get; }
            public int Sub { get; }
            /// <summary>0 for a ground-level source road, else the bridge's (tunnel's) level.</summary>
            public int SourceLevel { get; }
            /// <summary>
            /// A piece the other pass plans (a tunnel or its ramp while bridges are planned, a bridge or
            /// its ramp while tunnels are): it stays where it is and is never used as a ramp.
            /// </summary>
            public bool Fixed { get; }
            /// <summary>
            /// A piece of another network beneath (the roads, for the Paths Layer, with
            /// <see cref="GradeRules.AnchorBeneath"/>): cleared as a ground piece, but never a ramp.
            /// </summary>
            public bool Anchored { get; }
            public double HalfWidth { get; }
            /// <summary>The grade the piece is planned with: its own, or steeper on a fallback (<see cref="Steep"/>).</summary>
            public double Grade => Steep == 0 ? BaseGrade : Steep == 1 ? Math.Min(2 * BaseGrade, Math.Max(BaseGrade, Steepest)) : Math.Max(BaseGrade, Steepest);
            /// <summary>Ticket #87: steepened towards a dead end or a street junction (SteepenTowards).</summary>
            public bool Held { get; set; }
            /// <summary>The grade by road type (motorways 5%, other roads 8%) or the rules' own.</summary>
            public double BaseGrade { get; }
            /// <summary>The steepest grade a fallback may plan (the game's limit), or the base grade when there is no fallback.</summary>
            public double Steepest { get; }
            /// <summary>
            /// Ticket #85 fallback for a bridge or tunnel that cannot climb (descend) in time at its
            /// own grade: 1 plans it at twice its grade, 2 at the game's steepest; 0 at its own.
            /// </summary>
            public int Steep { get => _steep; set { Touch(); _steep = value; } }
            public double Length => RoadsFinish.LengthOf(Road);
            public double[] T { get { if (_parameters == null) Sample(); return _parameters!; } }
            public RoadPoint[] Points => _points ?? Sample();
            /// <summary>Required road surface height per sample (relative to sea level), or -infinity.</summary>
            public double[] Required => _required ??= new double[Points.Length];

            private double[]? _parameters, _required;
            private RoadPoint[]? _points;
            public double?[]? WaterSurfaces, LowestTerrain;

            private RoadPoint[] Sample()
            {
                int m = Math.Max(2, (int)Math.Ceiling(Length / (SourceLevel > 0 ? SampleMetres : GroundSampleMetres)));
                _parameters = new double[m + 1];
                _points = new RoadPoint[m + 1];
                for (int k = 0; k <= m; k++)
                {
                    _parameters[k] = k / (double)m;
                    _points[k] = RoadsFinish.PointAt(Road, _parameters[k]);
                }
                return _points;
            }
            public List<(Item? Beneath, int Sample, RoadPoint At, double BeneathHeight)> Crossings { get { Touch(); return _crossings; } }
            public List<(Item Other, double OtherT, RoadPoint At, double Sine)>?[]? CrossingGeometry { get; set; }
            /// <summary>The pieces whose course crosses this one's, found once (<see cref="Work.Beneath"/>).</summary>
            public Item[]? Crossers { get; set; }
            /// <summary>The bridge run it belongs to (a ramp piece too), or -1.</summary>
            public int Run { get => _run; set { Touch(); _run = value; } }
            public bool Ramp { get => _ramp; set { Touch(); _ramp = value; } }
            /// <summary>For a ramp piece: the length of ramp from the nearest bridge to its start and to its end (0 on a bridge piece).</summary>
            public double RampStart { get => _rampStart; set { Touch(); _rampStart = value; } }
            public double RampEnd { get => _rampEnd; set { Touch(); _rampEnd = value; } }

            // Save the state an unsuccessful trial puts back (Work.Solve and Work.Repair), for
            // each piece the try touches when it first touches it, instead of for every piece of the
            // network before each try (Amsterdam: 766 runs over 50,571 pieces).
            private int _steep, _run = -1;
            private bool _ramp, _solved, _removed;
            private double _rampStart, _rampEnd, _startHeight, _endHeight;
            private readonly List<(Item?, int, RoadPoint, double)> _crossings = new List<(Item?, int, RoadPoint, double)>();
            private Journal? _journal;
            private int _stamp;
            private (int Steep, int Run, bool Ramp, bool Solved, bool Removed, double RampStart, double RampEnd, double StartHeight, double EndHeight, List<(Item?, int, RoadPoint, double)>? Crossings) _saved;

            public void Keep(Journal journal) => _journal = journal;

            private void Touch()
            {
                Journal? j = _journal;
                if (j == null || !j.Active || _stamp == j.Stamp) return;
                _stamp = j.Stamp;
                _saved = (_steep, _run, _ramp, _solved, _removed, _rampStart, _rampEnd, _startHeight, _endHeight, _crossings.Count > 0 ? _crossings.ToList() : null);
                j.Touched.Add(this);
            }

            /// <summary>Back to the state saved when the current try first touched it.</summary>
            public void PutBack()
            {
                _steep = _saved.Steep; _run = _saved.Run; _ramp = _saved.Ramp; _solved = _saved.Solved;
                _removed = _saved.Removed;
                _rampStart = _saved.RampStart; _rampEnd = _saved.RampEnd; _startHeight = _saved.StartHeight; _endHeight = _saved.EndHeight;
                _crossings.Clear();
                if (_saved.Crossings != null) _crossings.AddRange(_saved.Crossings);
                ForgetSaved();
            }
            public void ForgetSaved() => _saved = default;
            public double RampAt(string node) => node == StartId ? RampStart : RampEnd;
            /// <summary>The connected run of bridge pieces it belongs to (bridge pieces only), for the counts.</summary>
            public int Component { get; set; } = -1;
            /// <summary>For a bridge piece beside the other carriageway of its divided road: its samples and the nearest sample of that carriageway.</summary>
            public List<(int Sample, Item Twin, int TwinSample)> Twins { get; } = new List<(int, Item, int)>();
            /// <summary>For an unnamed bridge piece: the same for an unnamed deck beside it, outlines touching (levelled after planning).</summary>
            public List<(int Sample, Item Twin, int TwinSample)> Loose { get; } = new List<(int, Item, int)>();
            /// <summary>
            /// For a tunnel piece: its leg, the chain of tunnel pieces between portals and underground
            /// junctions (ticket #78). For a ramp piece: the leg its ramp comes from. Else -1.
            /// </summary>
            public int Leg { get; set; } = -1;
            public bool Removed { get => _removed; set { Touch(); _removed = value; } }
            public bool Solved { get => _solved; set { Touch(); _solved = value; } }
            public double StartHeight { get => _startHeight; set { Touch(); _startHeight = value; } }
            public double EndHeight { get => _endHeight; set { Touch(); _endHeight = value; } }
            public string StartId => Road.StartEndpoint;
            public string EndId => Road.EndEndpoint;
            public double HeightAt(double t) => _startHeight + (_endHeight - _startHeight) * t;
        }

        /// <summary>The pieces a try touched (<see cref="Item.PutBack"/>), while one is open.</summary>
        private sealed class Journal
        {
            public bool Active;
            public int Stamp;
            public readonly List<Item> Touched = new List<Item>();

            public void Open() { Stamp++; Touched.Clear(); Active = true; }

            /// <summary>Puts every touched piece back and closes the try.</summary>
            public void Undo()
            {
                Active = false;
                foreach (Item i in Touched) i.PutBack();
                Touched.Clear();
            }

            public void KeepChanges()
            {
                Active = false;
                foreach (Item i in Touched) i.ForgetSaved();
                Touched.Clear();
            }
        }

        private sealed class Node
        {
            public Node(string id, RoadPoint position, double ground) { Id = id; Position = position; Ground = ground; }
            public string Id { get; }
            public RoadPoint Position { get; }
            public double Ground { get; }
            public List<Item> Items { get; } = new List<Item>();
        }

        private sealed class Work
        {
            private readonly List<Item> _items = new List<Item>();
            private readonly Dictionary<string, Node> _nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
            private readonly Dictionary<(int, int), List<(Item Item, int Segment)>> _grid = new Dictionary<(int, int), List<(Item, int)>>();
            private readonly Dictionary<(int, int), List<(Item Item, int Segment)>> _raisedGrid = new Dictionary<(int, int), List<(Item, int)>>();
            private readonly Dictionary<(int, int), List<Item>> _cellCandidates = new Dictionary<(int, int), List<Item>>();
            private readonly Func<double, double, double> _ground;
            private readonly WaterPlan? _water;
            private readonly Dictionary<string, string> _failed = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly HashSet<string> _rampFeatures = new HashSet<string>(StringComparer.Ordinal);
            private readonly List<List<Item>> _runs = new List<List<Item>>();
            private readonly List<int> _runLevel = new List<int>();
            // While a run is tried on its own: the pieces of other runs it ramps along (their own needs not counted).
            private readonly HashSet<Item> _borrowed = new HashSet<Item>();
            // Crossings of a raised piece over another found too low after planning (over, beneath).
            private readonly HashSet<(Item, Item)> _forced = new HashSet<(Item, Item)>();
            // Raised roads left passing over another road with less than the clearance, with the report note.
            private readonly Dictionary<string, string> _low = new Dictionary<string, string>(StringComparer.Ordinal);
            /// <summary>Roads with an end left above the ground at a dead end the ramp could not come down to.</summary>
            private readonly HashSet<string> _hanging = new HashSet<string>(StringComparer.Ordinal);
            internal const string HangingEndNote = "one end stays raised at a dead end: its ramp could not come down to the ground within the grade limits";

            public int Planned { get; private set; }
            public int Skipped { get; private set; }
            public int Ramps { get; private set; }

            // Tunnels: the same solve mirrored. Every height inside Work (item heights, node ground,
            // requirements) is _sign times the real height, so "raised over" becomes "lowered under".
            private readonly bool _down;
            private readonly double _sign;
            private readonly Func<double, double, double> _realGround;
            private readonly double _clearance;
            // What a crossing found too low after planning needs in this repair attempt (see Repair).
            private double _forcedNeed;
            private readonly string _noun;

            /// <param name="down">False for bridges, true for tunnels (levels are the depth order, 1 just below ground).</param>
            /// <param name="isFixed">Pieces the other pass plans: left where they are, never ramps.</param>
            private readonly GradeRules _rules;
            private readonly ISet<string>? _motorwayMainlines;
            private readonly ISet<string>? _explicitTunnels;
            private readonly Dictionary<string, Item> _tunnelBodies = new Dictionary<string, Item>(StringComparer.Ordinal);
            private readonly Dictionary<Item, List<(int Sample, Item Mainline, RoadPoint At)>> _motorwayOverlaps
                = new Dictionary<Item, List<(int, Item, RoadPoint)>>();
            private readonly HashSet<int> _outlineAttempts = new HashSet<int>();
            private readonly HashSet<int> _withoutMotorwayOutlines = new HashSet<int>();
            private readonly HashSet<int> _coastalApproachRuns = new HashSet<int>();
            private readonly HashSet<int> _coastalApproachFallback = new HashSet<int>();

            public Work(bool down, IReadOnlyList<RoadSubmission> pieces, IReadOnlyDictionary<string, int> levels, Func<RoadSubmission, bool> isFixed,
                RoadCatalogue catalogue, Func<double, double, double> ground, WaterPlan? water, GradeRules rules, HashSet<RoadSubmission> beneath,
                double endsWithin, HashSet<string>? joinedElsewhere, Func<RoadSubmission, bool>? absorbable = null,
                ISet<string>? motorwayMainlines = null, ISet<string>? explicitTunnels = null)
            {
                _motorwayMainlines = motorwayMainlines;
                _explicitTunnels = explicitTunnels;
                _endsWithin = endsWithin; _joinedElsewhere = joinedElsewhere; _absorbable = absorbable;
                _down = down; _sign = down ? -1d : 1d; _realGround = ground; _water = water; _rules = rules;
                Func<double, double, double> real = ground;
                _ground = down ? (x, z) => -real(x, z) : real;
                _clearance = down ? rules.DepthMetres : rules.ClearanceMetres;
                _forcedNeed = _clearance;
                _noun = down ? "tunnel" : "bridge";
                var types = catalogue.Types.GroupBy(t => t.PrefabId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                var ends = new Dictionary<string, List<RoadSubmission>>(StringComparer.Ordinal);
                foreach (RoadSubmission s in pieces)
                    foreach (string id in new[] { s.StartEndpoint, s.EndEndpoint })
                    {
                        if (!ends.TryGetValue(id, out List<RoadSubmission>? list)) ends.Add(id, list = new List<RoadSubmission>());
                        list.Add(s);
                    }
                for (int i = 0; i < pieces.Count; i++)
                {
                    RoadSubmission s = pieces[i];
                    types.TryGetValue(s.PrefabId, out RoadType? type);
                    bool anchored = rules.AnchorBeneath && beneath.Contains(s);
                    double? grade = anchored ? null : rules.Grade;
                    if (!TryLevel(levels, s, down, out int level)) { Add(new Item(s, i, 0, 0, type, isFixed(s), grade, anchored, rules.SteepestGrade)); continue; }
                    // Short pieces, so the profile can follow what the bridge crosses.
                    double minimum = type != null ? RoadsCleanup.ConnectedMinimumMeters(type) : 2 * (RoadsCleanup.MinimumEdgeLengthFloorMeters + 0.16);
                    double[]? cuts = RoadsFinish.Cuts(s, DeckPieceMetres, minimum * 1.2);
                    if (cuts != null) cuts = KeepPastSplits(s, cuts, type, types, ends, levels, down);
                    if (cuts == null) { Add(new Item(s, i, 0, level, type, false, grade, false, rules.SteepestGrade)); continue; }
                    // Distinct from the bridges' cut nodes: the tunnel pass runs on the bridge pass's pieces.
                    string prefix = (down ? "tube:" : "deck:") + i.ToString(CultureInfo.InvariantCulture) + ":";
                    for (int k = 0; k + 1 < cuts.Length; k++)
                        Add(new Item(RoadsFinish.Segment(s, cuts[k], cuts[k + 1],
                            k == 0 ? s.StartEndpoint : prefix + k.ToString(CultureInfo.InvariantCulture),
                            k + 2 == cuts.Length ? s.EndEndpoint : prefix + (k + 1).ToString(CultureInfo.InvariantCulture)), i, k, level, type, false, grade, false, rules.SteepestGrade));
                }
                foreach (Item item in _items)
                {
                    // A cubic stays inside its controls' bounds. Allow for rounding at cell boundaries.
                    var (minX, minZ, maxX, maxZ) = RoadsFinish.Bounds(item.Road, item.HalfWidth + WidthMarginMetres + 1e-7);
                    for (int x = Cell(minX); x <= Cell(maxX); x++)
                        for (int z = Cell(minZ); z <= Cell(maxZ); z++)
                        {
                            if (!_cellCandidates.TryGetValue((x, z), out var items)) _cellCandidates.Add((x, z), items = new List<Item>());
                            items.Add(item);
                        }
                }
            }

            // Build the original segment list in the original item/segment order on the first query to a cell.
            private bool TrySegments((int X, int Z) cell, out List<(Item Item, int Segment)> segments, bool raisedOnly = false)
            {
                var grid = raisedOnly ? _raisedGrid : _grid;
                if (grid.TryGetValue(cell, out segments!)) return segments.Count != 0;
                if (!_cellCandidates.TryGetValue(cell, out var items)) return false;
                segments = new List<(Item, int)>();
                foreach (Item item in items)
                {
                    if (raisedOnly && item.SourceLevel == 0) continue;
                    RoadPoint[] points = item.Points;
                    double r = item.HalfWidth + WidthMarginMetres;
                    for (int k = 0; k + 1 < points.Length; k++)
                    {
                        RoadPoint a = points[k], b = points[k + 1];
                        if (cell.X >= Cell(Math.Min(a.X, b.X) - r) && cell.X <= Cell(Math.Max(a.X, b.X) + r)
                            && cell.Z >= Cell(Math.Min(a.Z, b.Z) - r) && cell.Z <= Cell(Math.Max(a.Z, b.Z) + r))
                            segments.Add((item, k));
                    }
                }
                grid.Add(cell, segments);
                return segments.Count != 0;
            }

            /// <summary>
            /// Ticket #87 (SF's Central Freeway / US 101 split east of South Van Ness): where another road
            /// leaves a deck piece's end at a shallow angle, their road surfaces overlap until they part.
            /// The game accepts that only between pieces sharing the junction (a raised piece cut further
            /// on overlaps the other road as an invalid shape), so the deck piece is not cut before the
            /// surfaces part: the deck cuts within that length of the end are dropped.
            /// </summary>
            private static double[]? KeepPastSplits(RoadSubmission s, double[] cuts, RoadType? type, Dictionary<string, RoadType> types, Dictionary<string, List<RoadSubmission>> ends,
                IReadOnlyDictionary<string, int> levels, bool down)
            {
                double half = (type?.WidthMeters ?? 16d) / 2d;
                double total = RoadsFinish.LengthOf(s);
                double keepStart = Math.Min(MaximumKeepMetres, Parting(s, true, half, total, types, ends, levels, down));
                double keepEnd = Math.Min(MaximumKeepMetres, Parting(s, false, half, total, types, ends, levels, down));
                if (keepStart <= 0 && keepEnd <= 0) return cuts;
                var along = cuts.Select(t => RoadsFinish.LengthOf(RoadsFinish.Segment(s, 0, t, s.StartEndpoint, s.EndEndpoint))).ToArray();
                var kept = new List<double> { 0d };
                for (int k = 1; k + 1 < cuts.Length; k++)
                    if (along[k] >= keepStart && total - along[k] >= keepEnd) kept.Add(cuts[k]);
                kept.Add(1d);
                return kept.Count < 3 ? null : kept.ToArray();
            }

            // How far along the piece from one end its surface still overlaps another deck (a piece of a
            // bridge in this pass) leaving the same end at less than 30 degrees (followed on through its
            // own continuation); 0 when none does. A long uncut piece follows what it crosses less
            // closely, so only decks splitting on the deck count, and at most MaximumKeepMetres.
            private static double Parting(RoadSubmission s, bool atStart, double half, double total, Dictionary<string, RoadType> types, Dictionary<string, List<RoadSubmission>> ends,
                IReadOnlyDictionary<string, int> levels, bool down)
            {
                string node = atStart ? s.StartEndpoint : s.EndEndpoint;
                if (!ends.TryGetValue(node, out List<RoadSubmission>? here) || here.Count < 2) return 0;
                RoadPoint p0 = atStart ? s.Start : s.End, q0 = atStart ? s.Control1 : s.Control2;
                double dx = q0.X - p0.X, dz = q0.Z - p0.Z, dl = Math.Sqrt(dx * dx + dz * dz);
                if (dl < 1e-9) return 0;
                int samples = Math.Max(4, (int)Math.Ceiling(total / 2d));
                var line = new RoadPoint[samples + 1];
                for (int k = 0; k <= samples; k++) line[k] = RoadsFinish.PointAt(s, atStart ? k / (double)samples : 1 - k / (double)samples);
                double keep = 0;
                foreach (RoadSubmission o in here)
                {
                    if (ReferenceEquals(o, s) || o.StartEndpoint == o.EndEndpoint || !TryLevel(levels, o, down, out int ol) || ol <= 0) continue;
                    bool oStart = o.StartEndpoint == node;
                    // A split (both leave the junction) or a merge (both arrive), not a divided road's
                    // two carriageways parting (one arrives, the other leaves).
                    if (oStart != atStart) continue;
                    RoadPoint a0 = oStart ? o.Start : o.End, b0 = oStart ? o.Control1 : o.Control2;
                    double ex = b0.X - a0.X, ez = b0.Z - a0.Z, el = Math.Sqrt(ex * ex + ez * ez);
                    if (el < 1e-9 || (dx * ex + dz * ez) / (dl * el) < Math.Cos(30 * Math.PI / 180)) continue;
                    double apart = half + (types.TryGetValue(o.PrefabId, out RoadType? ot) ? ot.WidthMeters : 16d) / 2d + WidthMarginMetres;
                    // The other road, followed on through junctions where only it continues, as a polyline.
                    var other = new List<RoadPoint>();
                    RoadSubmission c = o;
                    bool forward = oStart;
                    double followed = 0;
                    var seen = new HashSet<RoadSubmission> { s };
                    while (seen.Add(c) && followed < MaximumRampMetres)
                    {
                        double len = RoadsFinish.LengthOf(c);
                        int m = Math.Max(2, (int)Math.Ceiling(len / 2d));
                        for (int k = 0; k <= m; k++) other.Add(RoadsFinish.PointAt(c, forward ? k / (double)m : 1 - k / (double)m));
                        followed += len;
                        string next = forward ? c.EndEndpoint : c.StartEndpoint;
                        if (!ends.TryGetValue(next, out List<RoadSubmission>? there) || there.Count != 2) break;
                        RoadSubmission n = there[0] == c ? there[1] : there[0];
                        forward = n.StartEndpoint == next;
                        c = n;
                    }
                    double reached = 0;
                    for (int k = 1; k <= samples; k++)
                    {
                        if (Nearest(line[k], other) >= apart) break;
                        reached = total * k / samples;
                    }
                    keep = Math.Max(keep, reached);
                }
                return keep;
            }

            private static double Nearest(RoadPoint p, List<RoadPoint> line)
            {
                double best = double.PositiveInfinity;
                for (int k = 0; k + 1 < line.Count; k++)
                {
                    RoadPoint a = line[k], b = line[k + 1];
                    double vx = b.X - a.X, vz = b.Z - a.Z, l2 = vx * vx + vz * vz;
                    double t = l2 < 1e-12 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * vx + (p.Z - a.Z) * vz) / l2));
                    double x = a.X + vx * t - p.X, z = a.Z + vz * t - p.Z;
                    best = Math.Min(best, x * x + z * z);
                }
                return Math.Sqrt(best);
            }

            private readonly double _endsWithin;
            private readonly HashSet<string>? _joinedElsewhere;
            // Ticket-121: pieces the other pass planned that this pass may still use as a ramp (tunnels: a
            // bridge's ramp passing over nothing). Such a piece keeps the other pass's height at its far end.
            private readonly Func<RoadSubmission, bool>? _absorbable;
            // Runs planned again without taking over the other pass's ramps: with them they came out steeper than the game allows.
            private readonly HashSet<int> _noAbsorb = new HashSet<int>();
            // Runs that took over one of the other pass's ramps in a try.
            private readonly HashSet<int> _tookOver = new HashSet<int>();
            private const string SteeperThanGameReason = "would be steeper than the game's";

            // A piece of the other pass taken over as a ramp of this one (ticket-121).
            private static bool Absorbed(Item i) => i.Fixed && i.Run >= 0 && !i.Removed;

            // Whether a piece of the other pass still stands at a node as it was planned there.
            private static bool StillFixed(Item i) => i.Fixed && i.Run < 0 && !i.Removed;

            // The heights a run's profile holds at nodes where it joins a road of the other pass at that road's
            // level (ticket #85), and where a piece taken over from the other pass meets the rest of it (ticket-121).
            private Dictionary<string, double>? JoinsFor(List<Item> run)
            {
                Dictionary<string, double>? joins = null;
                foreach (Item i in run)
                {
                    if (!Absorbed(i)) continue;
                    foreach ((string id, double h) in new[] { (i.StartId, i.Road.StartHeightMetres), (i.EndId, i.Road.EndHeightMetres) })
                        if (_nodes[id].Items.Any(StillFixed))
                            (joins ??= _joinHeight == null ? new Dictionary<string, double>(StringComparer.Ordinal) : new Dictionary<string, double>(_joinHeight, StringComparer.Ordinal))[id] = _sign * h;
                }
                return joins ?? _joinHeight;
            }
            // Dead ends that could not come down to the ground even at the steepest grade: left in the air.
            private readonly HashSet<string> _floating = new HashSet<string>(StringComparer.Ordinal);

            // Ticket #87: a node only one piece reaches (nothing else joins it, inside the map) is held
            // at the ground like an abutment, so a ramp into a dead-end street comes down to it.
            private bool DeadEnd(string id)
            {
                if (_endsWithin <= 0 || _floating.Contains(id) || (_joinedElsewhere != null && _joinedElsewhere.Contains(id))) return false;
                Node node = _nodes[id];
                if (Math.Max(Math.Abs(node.Position.X), Math.Abs(node.Position.Z)) >= _endsWithin) return false;
                int count = 0;
                foreach (Item i in node.Items) if (!i.Removed && ++count > 1) return false;
                return count == 1;
            }

            private readonly Journal _journal = new Journal();

            private void Add(Item item)
            {
                item.Keep(_journal);
                _items.Add(item);
                NodeAt(item.StartId, item.Road.Start).Items.Add(item);
                NodeAt(item.EndId, item.Road.End).Items.Add(item);
            }

            private Node NodeAt(string id, RoadPoint p)
            {
                if (!_nodes.TryGetValue(id, out Node? node)) _nodes.Add(id, node = new Node(id, p, _ground(p.X, p.Z)));
                return node;
            }

            private static int Cell(double v) => (int)Math.Floor(v / CellMetres);

            public void Solve()
            {
                var step = PlanTiming.Time(_rules.Title, _noun + "s: joins, twins and runs");
                if (_down) FindJoins();
                FindTwins();
                // Runs: bridge pieces connected through shared ends (and the carriageways of one
                // divided road side by side), lowest level first.
                var seen = new HashSet<Item>();
                var runs = new List<List<Item>>();
                int components = 0;
                foreach (Item start in _items.Where(i => i.SourceLevel > 0))
                {
                    if (!seen.Add(start)) continue;
                    var run = new List<Item> { start };
                    for (int i = 0; i < run.Count; i++)
                    {
                        Item item = run[i];
                        if (item.Component < 0)
                        {
                            // A new connected run of bridge pieces: number it for the counts.
                            var component = new List<Item> { item };
                            item.Component = components;
                            for (int j = 0; j < component.Count; j++)
                                foreach (string id in new[] { component[j].StartId, component[j].EndId })
                                    foreach (Item next in _nodes[id].Items)
                                        if (next.SourceLevel > 0 && next.Component < 0) { next.Component = components; component.Add(next); }
                            components++;
                        }
                        foreach (string id in new[] { item.StartId, item.EndId })
                            foreach (Item next in _nodes[id].Items)
                                if (next.SourceLevel > 0 && seen.Add(next)) run.Add(next);
                        foreach (var twin in item.Twins)
                            if (seen.Add(twin.Twin)) run.Add(twin.Twin);
                    }
                    runs.Add(run);
                }
                foreach (List<Item> run in runs.OrderBy(r => r.Max(i => i.SourceLevel)).ThenBy(r => r.Min(i => i.Order)))
                {
                    foreach (Item i in run) i.Run = _runs.Count;
                    _runs.Add(run);
                    _runLevel.Add(run.Max(i => i.SourceLevel));
                    _runSteep.Add(0);
                    if (_down) AssignLegs(run);
                }
                step.Dispose();
                step = PlanTiming.Time(_rules.Title, _noun + "s: each run alone (" + _runs.Count.ToString(CultureInfo.InvariantCulture) + " runs, " + _items.Count.ToString(CultureInfo.InvariantCulture) + " pieces)");
                // First each run on its own, free to ramp down every road it reaches (another bridge's
                // too): one that cannot be planned even so cannot be planned with others either, and is
                // left out now, so it does not hold up the bridges whose ramps it would share.
                for (int index = 0; index < _runs.Count; index++)
                {
                    string? why;
                    int steep = 0;
                    while (true)
                    {
                        // Everything the try changes is put back after it (the pieces it touched).
                        _journal.Open();
                        List<Item> alone = _runs[index].ToList();
                        _culprit = -1;
                        SetSteep(_runs[index], steep);
                        why = SolveRun(index, alone, null);
                        bool canSteepen = why != null && CanRetrySteeper(_runs[index], why);
                        _journal.Undo();
                        _borrowed.Clear();
                        // Steeper than the game allows only by taking over the other pass's ramp: without it (ticket-121).
                        if (why != null && why.Contains(SteeperThanGameReason) && _noAbsorb.Add(index)) { steep = 0; continue; }
                        // Too steep at its own grade: steeper (ticket #85), before anything is left out.
                        if (steep < MaxSteep && canSteepen) { steep++; continue; }
                        // A run that took over the other pass's ramps and still failed: again without them (ticket-121).
                        if (why != null && _tookOver.Contains(index) && _noAbsorb.Add(index)) { steep = 0; continue; }
                        if (why != null && _coastalApproachRuns.Contains(index) && _coastalApproachFallback.Add(index)) { steep = 0; continue; }
                        // Keep the mapped span if an adjacent approach cannot clear the full width.
                        if (why != null && _outlineAttempts.Contains(index) && _withoutMotorwayOutlines.Add(index)) { steep = 0; continue; }
                        // A tunnel network loses only the leg that cannot be planned, and tries again.
                        if (why == null || !Peel(index, why)) break;
                        steep = 0;
                    }
                    if (why == null) { SetSteep(_runs[index], steep); _runSteep[index] = steep; continue; }
                    foreach (Item i in _runs[index])
                    {
                        i.Removed = true;
                        if (!_failed.ContainsKey(i.Road.Feature)) _failed.Add(i.Road.Feature, FailedReason(i.Road, why));
                    }
                    _runs[index] = new List<Item>();
                }
                step.Dispose();
                step = PlanTiming.Time(_rules.Title, _noun + "s: runs together");
                var done = new bool[_runs.Count];
                // Runs that could be planned on their own only steeper come last, each joining the plan
                // the others made without them, so they do not change how the others are planned.
                var steeper = new List<int>();
                for (int index = 0; index < _runs.Count; index++)
                {
                    if (_runSteep[index] == 0 || _runs[index].Count == 0) continue;
                    steeper.Add(index);
                    done[index] = true;
                    foreach (Item i in _runs[index]) i.Removed = true;
                }
                for (int index = 0; index < _runs.Count; index++)
                {
                    if (done[index] || _runs[index].Count == 0) continue;
                    done[index] = true;
                    SolveGroup(index, done);
                }
                foreach (int index in steeper)
                {
                    foreach (Item i in _runs[index]) i.Removed = false;
                    SolveGroup(index, done);
                }
                step.Dispose();
                step = PlanTiming.Time(_rules.Title, _noun + "s: repair and levelling");
                Repair(done);
                if (!_down) LevelTwins();
                NoteSteep();
                foreach (Item i in _items.Where(i => i.Ramp && !i.Removed)) { _rampFeatures.Add(i.Road.Feature); Ramps++; }
                Planned = _items.Where(i => i.SourceLevel > 0 && !i.Removed).Select(i => i.Component).Distinct().Count();
                Skipped = _items.Where(i => i.SourceLevel > 0 && i.Removed).Select(i => i.Component).Distinct().Count();
                step.Dispose();
            }

            /// <summary>
            /// Decks side by side (ticket #78: SF's Central Freeway carriageways 222603227 and
            /// 222603229, neither with a name or ref, overlapping in outline 2-4 m apart in height, so the
            /// game refused or forced nearly every piece). After planning, the lower deck's own interior
            /// joins (between its deck pieces, where no other road meets it) are raised to the other
            /// deck's height beside them, within its grade from the joins that stay; nothing else moves,
            /// so every junction keeps its height. Only raising: what it crosses keeps its clearance; a
            /// deck with a road passing over it is left as it is. Tying the two in the solve instead made
            /// it climb round after round (the ramps around them clearing each other again each round:
            /// 44 m in SF), so this is done once, at the end.
            /// </summary>
            private void LevelTwins()
            {
                var loose = _items.Where(i => (i.Loose.Count > 0 || i.Twins.Count > 0 && HighwayJoin(i))
                    && !i.Removed && i.Run >= 0).ToList();
                if (loose.Count == 0) return;
                var over = new HashSet<Item>(_items.Where(i => !i.Removed && i.Run >= 0).SelectMany(i => i.Crossings).Where(c => c.Beneath != null).Select(c => c.Beneath!));
                var current = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (Item i in _items.Where(i => !i.Removed && i.Run >= 0)) { current[i.StartId] = i.StartHeight; current[i.EndId] = i.EndHeight; }
                // An interior join can have a raised ramp attached. Carry it up with the deck
                // only when every arm is already raised and the approach can keep its grade.
                var interior = new Dictionary<string, bool>(StringComparer.Ordinal);
                bool Interior(string id)
                {
                    if (!interior.TryGetValue(id, out bool fits)) interior.Add(id, fits = FitsInterior(id));
                    return fits;
                }
                bool FitsInterior(string id)
                {
                    Item[] here = _nodes[id].Items.Where(i => !i.Removed).ToArray();
                    if (here.Any(i => i.Run < 0 || over.Contains(i))) return false;
                    Item[] decks = here.Where(i => i.SourceLevel > 0 && !i.Ramp).ToArray();
                    return decks.Length == 2 && (here.Length == 2 && decks[0].Road.SourceId == decks[1].Road.SourceId
                        || here.Any(i => i.BaseGrade == MotorwayGrade) && decks[0].SourceLevel == decks[1].SourceLevel && decks[0].Road.Name.Length > 0
                        && decks[0].Road.Name == decks[1].Road.Name
                        && (decks[0].EndId == id) != (decks[1].EndId == id));
                }
                var target = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (Item a in loose)
                    foreach ((int k, Item b, int kb) in a.Loose.Concat(a.Twins.Where(t => HighwayJoin(a) && OppositeDecks(a, t.Item2, t.Item1, t.Item3))))
                    {
                        if (b.Removed || b.Run < 0 || (k != 0 && k != a.Points.Length - 1)) continue;
                        string id = k == 0 ? a.StartId : a.EndId;
                        double t = b.HeightAt(b.T[kb]);
                        if (Interior(id) && t > current[id] + ToleranceMetres) target[id] = Math.Max(t, target.TryGetValue(id, out double v) ? v : t);
                    }
                if (target.Count == 0) return;
                var height = new Dictionary<string, double>(current, StringComparer.Ordinal);
                foreach (var p in target) height[p.Key] = p.Value;
                // Within each piece's grade of its neighbours, never below the plan.
                var pieces = _items.Where(i => !i.Removed && i.Run >= 0 && (target.ContainsKey(i.StartId) || target.ContainsKey(i.EndId))).ToList();
                var chain = new HashSet<Item>(pieces);
                for (int k = 0; k < pieces.Count; k++)
                    foreach (string id in new[] { pieces[k].StartId, pieces[k].EndId })
                        if (Interior(id)) foreach (Item n in _nodes[id].Items) if (!n.Removed && chain.Add(n)) pieces.Add(n);
                for (int pass = 0; pass < 200; pass++)
                {
                    bool changed = false;
                    foreach (Item i in pieces)
                        foreach ((string u, string v) in new[] { (i.StartId, i.EndId), (i.EndId, i.StartId) })
                        {
                            if (!Interior(u)) continue;
                            double grade = target.ContainsKey(u) && i.Ramp && i.BaseGrade == MotorwayGrade
                                ? Math.Max(i.Grade, Math.Min(2 * i.BaseGrade, i.Steepest)) : i.Grade;
                            double limit = Math.Max(current[u], height[v] + grade * i.Length);
                            if (height[u] > limit + 1e-9) { height[u] = limit; changed = true; }
                        }
                    if (!changed) break;
                }
                foreach (Item i in pieces)
                {
                    if ((i.Road.Name.Length > 0 || i.Ramp) && (height[i.StartId] > current[i.StartId] + ToleranceMetres
                        || height[i.EndId] > current[i.EndId] + ToleranceMetres))
                        _levelledDecks.Add(i.Road.Feature);
                    i.StartHeight = height[i.StartId];
                    i.EndHeight = height[i.EndId];
                }
                Levelled = height.Count(p => p.Value > current[p.Key] + ToleranceMetres);

                static bool OppositeDecks(Item a, Item b, int ka, int kb)
                {
                    var da = Direction(a, ka);
                    var db = Direction(b, kb);
                    return da.Dx * db.Dx + da.Dz * db.Dz <= -TwinParallel;
                }
            }

            private bool HighwayJoin(Item i) => i.BaseGrade == MotorwayGrade
                || _nodes[i.StartId].Items.Any(a => a.BaseGrade == MotorwayGrade)
                || _nodes[i.EndId].Items.Any(a => a.BaseGrade == MotorwayGrade);

            /// <summary>Ends of bridge (tunnel) pieces left out where no planned piece of this pass ends (ticket-121).</summary>
            public IEnumerable<string> LeftOutEnds()
            {
                var kept = new HashSet<string>(_items.Where(i => !i.Removed && (i.SourceLevel > 0 || i.Run >= 0)).SelectMany(i => new[] { i.StartId, i.EndId }), StringComparer.Ordinal);
                return _items.Where(i => i.Removed && i.SourceLevel > 0).SelectMany(i => new[] { i.StartId, i.EndId }).Where(id => !kept.Contains(id)).Distinct();
            }

            /// <summary>Interior joins raised to the separate deck beside them (<see cref="LevelTwins"/>).</summary>
            public int Levelled { get; private set; }
            private readonly HashSet<string> _levelledDecks = new HashSet<string>(StringComparer.Ordinal);

            // Ticket #85: a tunnel meeting a bridge or its ramp where that is raised (Presidio Parkway,
            // San Jose Avenue, Monaco's tunnels under Boulevard du Larvotto) joins it at its level: the
            // join is an abutment at the raised road's height (inside Work: _sign times it), and the
            // tunnel descends from there into the ground at its grade instead of needing a ramp down
            // the raised road, which it cannot have. _joinElevation: the raised road's elevation there,
            // which the tunnel piece takes at that end. _fromJoin: along the tunnel pieces, the nearest
            // join and how far it is (the tunnel may stand above the ground as far as its descent from
            // the join takes).
            private Dictionary<string, double>? _joinHeight;
            private readonly Dictionary<string, double> _joinElevation = new Dictionary<string, double>(StringComparer.Ordinal);
            private readonly Dictionary<string, (double Distance, double Height)> _fromJoin = new Dictionary<string, (double, double)>(StringComparer.Ordinal);

            // The real elevation of a planned node (height inside Work: _sign times the real one). A
            // tunnel node still above the ground on its descent from a join keeps that height.
            private double Elevation(string id, double height)
            {
                // Where a piece taken over from the other pass meets the rest of it, that piece's planned elevation.
                Item? kept = _nodes[id].Items.FirstOrDefault(StillFixed);
                Item? absorbed = _nodes[id].Items.FirstOrDefault(Absorbed);
                if (kept != null && absorbed != null)
                {
                    double old = absorbed.StartId == id ? absorbed.Road.StartElevationMetres : absorbed.Road.EndElevationMetres;
                    if (!_down || Math.Abs(old) > 0.5) return old;
                    SnapToGround();
                    return 0d;
                }
                // A join at a raised road's level (ticket #85), unless that road was taken over there.
                if (absorbed == null && _joinElevation.TryGetValue(id, out double joined)) return joined;
                double over = _sign * (height - _nodes[id].Ground);
                if (_down && over > 0.01 && Descent().Contains(id)) return over;
                double elevation = _sign * Math.Max(0d, height - _nodes[id].Ground);
                // A bridge's ramp ending within the join margin of the ground at a portal at the ground comes down
                // to it (Amsterdam's Burgemeester Stramanweg ramp ended 0.49 m up at its tunnel, ticket-121).
                if (_down && kept != null && Math.Abs(elevation) < 0.01) SnapToGround();
                return elevation;

                void SnapToGround()
                {
                    foreach (Item k in _nodes[id].Items.Where(StillFixed))
                    {
                        if (k.StartId == id && Math.Abs(k.Road.StartElevationMetres) <= 0.5d) k.Road.StartElevationMetres = 0d;
                        if (k.EndId == id && Math.Abs(k.Road.EndElevationMetres) <= 0.5d) k.Road.EndElevationMetres = 0d;
                    }
                }
            }

            // The planned tunnel nodes above the ground reached from a join through nodes above the
            // ground (a dip further on, after the tunnel went under, stays at ground elevation).
            private HashSet<string>? _descent;
            private HashSet<string> Descent()
            {
                if (_descent != null) return _descent;
                _descent = new HashSet<string>(StringComparer.Ordinal);
                var queue = new Queue<string>(_joinElevation.Keys);
                while (queue.Count > 0)
                {
                    string id = queue.Dequeue();
                    foreach (Item i in _nodes[id].Items.Where(i => !i.Fixed && !i.Removed && i.Solved))
                    {
                        string to = i.StartId == id ? i.EndId : i.StartId;
                        double h = i.StartId == id ? i.EndHeight : i.StartHeight;
                        if (_joinElevation.ContainsKey(to) || _sign * (h - _nodes[to].Ground) <= 0.01 || !_descent.Add(to)) continue;
                        queue.Enqueue(to);
                    }
                }
                return _descent;
            }

            private void FindJoins()
            {
                foreach (Node node in _nodes.Values)
                {
                    Item? raised = node.Items.FirstOrDefault(i => i.Fixed && !i.Removed && Math.Abs(i.StartId == node.Id ? i.Road.StartElevationMetres : i.Road.EndElevationMetres) > 0.5);
                    if (raised == null || !node.Items.Any(i => !i.Fixed)) continue;
                    bool atStart = raised.StartId == node.Id;
                    (_joinHeight ??= new Dictionary<string, double>(StringComparer.Ordinal))[node.Id] = _sign * (atStart ? raised.Road.StartHeightMetres : raised.Road.EndHeightMetres);
                    _joinElevation[node.Id] = atStart ? raised.Road.StartElevationMetres : raised.Road.EndElevationMetres;
                }
                if (_joinHeight == null) return;
                var queue = new SortedSet<(double D, string Id)>(Comparer<(double, string)>.Create((x, y) => { int c = x.Item1.CompareTo(y.Item1); return c != 0 ? c : string.CompareOrdinal(x.Item2, y.Item2); }));
                foreach (var j in _joinHeight) { _fromJoin[j.Key] = (0d, j.Value); queue.Add((0d, j.Key)); }
                while (queue.Count > 0)
                {
                    var top = queue.Min;
                    queue.Remove(top);
                    // The descent is back under the ground here: past it the tunnel stays under the
                    // ground as anywhere else (no stretch above the ground in a dip further on).
                    double grade = _nodes[top.Id].Items.Where(i => !i.Fixed).Select(i => i.Grade).DefaultIfEmpty(StreetGrade).Min();
                    if (top.D > 0 && _fromJoin[top.Id].Height + grade * top.D >= _nodes[top.Id].Ground - _rules.AboveGroundMetres) continue;
                    foreach (Item i in _nodes[top.Id].Items.Where(i => !i.Fixed))
                    {
                        string to = i.StartId == top.Id ? i.EndId : i.StartId;
                        double d = top.D + i.Length;
                        if (d > 2 * MaximumRampMetres) continue;
                        if (_fromJoin.TryGetValue(to, out var known) && known.Distance <= d) continue;
                        if (_fromJoin.ContainsKey(to)) queue.Remove((known.Distance, to));
                        _fromJoin[to] = (d, _fromJoin[top.Id].Height);
                        queue.Add((d, to));
                    }
                }
            }

            // Ticket #85: a run that cannot climb (descend) in time at its own grade is planned at
            // twice its grade, then at the game's steepest, before it is left out. Its ramps take the
            // same grade (_steepNow while it is solved).
            private readonly List<int> _runSteep = new List<int>();
            private int _steepNow;
            // Repair keeps a run's first plan when re-planning fails at every supported grade.
            private bool _repairing;
            private readonly Dictionary<string, (string Note, bool Forced)> _steepNotes = new Dictionary<string, (string, bool)>(StringComparer.Ordinal);

            private int MaxSteep => _rules.SteepestGrade == null ? 0 : 2;

            private static bool CanSteepen(string why) =>
                why.Contains("needs a ramp longer than") || why.Contains("needs ramps down more than") || why.Contains("own crossings could not be cleared")
                || why.Contains("could not be raised") || why.Contains("could not be lowered") || why.Contains("ramp would have to run along");

            // Whether the bridge (tunnel) pieces of a run pass over (under) a road or water. A tunnel that
            // only has to stay under the ground is not planned steeper: its ramps would dig the approach
            // roads into cuts under bumps of the elevation model (ticket #75), for nothing above it.
            private bool Crosses(List<Item> run) => !_down || run.Any(i => i.SourceLevel > 0 && !i.Ramp && i.Crossings.Count > 0);

            private const string LowerJunction = "re-planning it would lower the junction of streets";

            // A mapped motorway tunnel can also run out of approach length on terrain alone.
            // Try the same grades as for a crossing before leaving a gap in the motorway.
            private bool CanRetrySteeper(List<Item> run, string reason) =>
                // A short mapped underpass can run out of approach at a surface junction.
                // Retry the existing ramp grades before giving up. The junction stays fixed.
                _down && _repairing && reason.Contains(LowerJunction) && _explicitTunnels != null
                    && run.Count(i => !i.Ramp) == 1
                    // At a merged portal the grade is shared by both carriageways.
                    // A steeper retry there can force the other approach past its limit.
                    && run.Any(i => !i.Ramp && _explicitTunnels.Contains(i.Road.SourceId) && i.Crossings.Count > 0
                        && !i.Road.StartEndpoint.StartsWith("divided:", StringComparison.Ordinal)
                        && !i.Road.EndEndpoint.StartsWith("divided:", StringComparison.Ordinal))
                || CanSteepen(reason) && (Crosses(run)
                || _explicitTunnels != null && reason.Contains("needs a ramp longer than")
                    && run.Where(i => !i.Ramp).All(i => i.BaseGrade == MotorwayGrade && _explicitTunnels.Contains(i.Road.SourceId)));

            private void SetSteep(List<Item> run, int steep)
            {
                _steepNow = steep;
                foreach (Item i in run) if (!i.Ramp) i.Steep = steep;
            }

            // The roads planned steeper than their usual grade, with how steep they came out.
            private void NoteSteep()
            {
                foreach (var g in _items.Where(i => !i.Removed && i.Run >= 0 && i.Steep > 0 && i.Length > 0).GroupBy(i => i.Road.Feature, StringComparer.Ordinal))
                {
                    double slope = g.Max(i => Math.Abs(i.EndHeight - i.StartHeight) / i.Length);
                    double usual = g.Max(i => i.BaseGrade);
                    if (slope <= usual + 1e-6) continue;
                    bool forced = slope > GameSteepestGrade + 1e-6;
                    _steepNotes[g.Key] = (SteeperReason + " " + _noun + " could be built: up to " + Percent(slope) + ", where " + Percent(usual) + " is planned for it"
                        + (forced ? ", steeper than the game's " + Percent(GameSteepestGrade) + " limit (built with the game's steep-slope check off)" : string.Empty), forced);
                }
            }

            // After every group is planned: a raised piece may still pass over another road too low
            // (a road raised later on another bridge's ramp under it, or a crossing next to a junction
            // the rules above pass over). Each such group is planned again with those crossings
            // counted, raising its envelope; if it then cannot be planned, it keeps its first plan and
            // the crossing is reported (nothing is lowered).
            private void Repair(bool[] done)
            {
                for (int round = 0; round < RepairRounds; round++)
                {
                    var low = LowCrossings();
                    if (low.Count == 0) return;
                    foreach (int index in low.Select(l => l.Over.Run).Distinct().ToArray())
                    {
                        if (index < 0 || _runs[index].Count == 0) continue;
                        var pairs = low.Where(l => l.Over.Run == index).Select(l => (l.Over, l.Beneath)).ToArray();
                        // The planned clearance first; failing that, the game's own (ticket-128): a
                        // crossing a little under 8.5 m builds, one left at a metre or two the game joins.
                        foreach (double need in new[] { _clearance, Math.Min(_clearance, GameClearanceMetres) }.Distinct())
                        {
                            var failed = new Dictionary<string, string>(_failed, StringComparer.Ordinal);
                            var steep = _runSteep.ToArray();
                            _journal.Open();
                            foreach (var pair in pairs) _forced.Add(pair);
                            _forcedNeed = need;
                            // The group's bridge pieces start again as one run, its ramps back at the ground.
                            List<Item> bridge = _runs[index].Where(i => !i.Ramp).ToList();
                            foreach (Item i in _runs[index]) { i.Solved = false; if (i.Ramp) { i.Ramp = false; i.Run = -1; i.RampStart = i.RampEnd = 0; i.Steep = 0; } }
                            _runs[index] = bridge;
                            _repairing = true;
                            SolveGroup(index, done);
                            _repairing = false;
                            _forcedNeed = _clearance;
                            if (bridge.All(i => !i.Removed)) { _journal.KeepChanges(); break; }
                            for (int r = 0; r < steep.Length; r++) _runSteep[r] = steep[r];
                            _journal.Undo();
                            RestoreRunOrder();
                            _failed.Clear();
                            foreach (var f in failed) _failed.Add(f.Key, f.Value);
                            foreach (var pair in pairs) _forced.Remove(pair);
                        }
                    }
                }
                // One note per crossing (ticket-128), the lowest where a pair crosses more than once.
                var said = new HashSet<(string, string)>();
                foreach (var l in LowCrossings().OrderBy(l => l.Clearance))
                {
                    if (!said.Add((l.Over.Road.Feature, l.Beneath.Road.Feature))) continue;
                    string note = LowNote(l.Clearance, l.Beneath.Road.Feature);
                    _low[l.Over.Road.Feature] = _low.TryGetValue(l.Over.Road.Feature, out string? before) ? before + "; " + note : note;
                }
            }

            private string LowNote(double clearance, string beneath)
            {
                string where = "it passes " + Metres(clearance) + (_down ? " under " : " over ") + beneath + ", ";
                string planned = Metres(_clearance) + (_down ? " depth planned for tunnels" : " clearance planned for bridges");
                return clearance >= GameClearanceMetres - ToleranceMetres
                    ? where + "less than the " + planned + " but within the game's " + Metres(GameClearanceMetres) + ", the most the grade limits allow"
                    : where + LowerThanGameReason + " (" + Metres(GameClearanceMetres) + ") and the " + planned + ", and could not be "
                      + (_down ? "lowered" : "raised") + " further within the grade limits (the game joins roads crossing within about 3.5 m into one junction, and refuses less than 7 m for clearance)";
            }

            // Every place where a raised piece passes over another planned piece (sharing no node with
            // it) with less than the road clearance.
            private List<(Item Over, Item Beneath, double Clearance)> LowCrossings()
            {
                var result = new List<(Item, Item, double)>();
                var seen = new HashSet<(Item, Item)>();
                foreach (Item s in _items.Where(i => i.Run >= 0 && !i.Removed))
                {
                    var geometry = CrossingGeometry(s);
                    for (int k = 0; k + 1 < s.Points.Length; k++)
                    {
                        if (geometry[k] is not { } crossings) continue;
                        RoadPoint p = s.Points[k], p1 = s.Points[k + 1];
                        double length = Math.Max(1e-9, Distance(p, p1));
                        foreach ((Item q, double tq, RoadPoint at, _) in crossings)
                        {
                            // A bridge passes over a tunnel without clearing it.
                            if (q.Removed || (q.Fixed && !_down)) continue;
                            double u = Distance(p, at) / length;
                            double over = s.HeightAt(s.T[k] + (s.T[k + 1] - s.T[k]) * u);
                            double beneath = q.Run >= 0 ? q.HeightAt(tq) : _ground(at.X, at.Z);
                            // A piece on a higher level goes over (whatever the heights now); on one level, the higher one.
                            bool above = s.SourceLevel != q.SourceLevel && !RampMeetsBridge(s, q) ? s.SourceLevel > q.SourceLevel : over >= beneath;
                            if (!above || over - beneath >= _clearance - ToleranceMetres || !seen.Add((s, q))) continue;
                            result.Add((s, q, over - beneath));
                        }
                    }
                }
                return result;
            }

            // A re-plan changes heights and group membership. The sampled curves and their crossings
            // stay fixed, so every grade attempt can use the same geometry.
            private List<(Item Other, double OtherT, RoadPoint At, double Sine)>?[] CrossingGeometry(Item item)
            {
                if (item.CrossingGeometry != null) return item.CrossingGeometry;
                var geometry = new List<(Item, double, RoadPoint, double)>?[item.Points.Length];
                for (int k = 0; k + 1 < item.Points.Length; k++)
                {
                    RoadPoint p = item.Points[k], p1 = item.Points[k + 1];
                    if (!TrySegments((Cell(p.X), Cell(p.Z)), out var list)) continue;
                    double minX = Math.Min(p.X, p1.X) - 0.001, maxX = Math.Max(p.X, p1.X) + 0.001;
                    double minZ = Math.Min(p.Z, p1.Z) - 0.001, maxZ = Math.Max(p.Z, p1.Z) + 0.001;
                    foreach ((Item q, int seg) in list)
                    {
                        if (q == item || q.StartId == item.StartId || q.StartId == item.EndId || q.EndId == item.StartId || q.EndId == item.EndId) continue;
                        RoadPoint a = q.Points[seg], b = q.Points[seg + 1];
                        if (Math.Max(a.X, b.X) < minX || Math.Min(a.X, b.X) > maxX || Math.Max(a.Z, b.Z) < minZ || Math.Min(a.Z, b.Z) > maxZ) continue;
                        if (!Crossing(p, p1, a, b, out double f, out double sine)) continue;
                        var at = new RoadPoint(a.X + (b.X - a.X) * f, a.Z + (b.Z - a.Z) * f);
                        (geometry[k] ??= new List<(Item, double, RoadPoint, double)>()).Add((q, q.T[seg] + (q.T[seg + 1] - q.T[seg]) * f, at, sine));
                    }
                }
                item.CrossingGeometry = geometry;
                return geometry;
            }

            private void RestoreRunOrder()
            {
                // A failed repair rebuilds runs in the initial piece order, including unaffected runs.
                for (int r = 0; r < _runs.Count; r++) _runs[r] = new List<Item>();
                foreach (Item item in _items)
                    if (item.Run >= 0 && !item.Removed) _runs[item.Run].Add(item);
            }

            // The carriageways of one divided road crossing side by side: bridge pieces with the same            // name on other source roads, parallel and beside each other. Each sample of a piece is
            // matched to the nearest sample of the other carriageway straight across.
            private void FindTwins()
            {
                // Unnamed decks (no name, no ref) are matched only side by side with their outlines
                // touching, and never with a road they meet at a junction (a ramp leaving the deck, its
                // next stretch): those are levelled after planning (LevelTwins), not tied in the solve.
                Dictionary<string, HashSet<string>>? ends = null;
                foreach (Item a in _items.Where(i => i.SourceLevel > 0))
                {
                    bool unnamed = a.Road.Name.Length == 0;
                    bool highway = !unnamed && HighwayJoin(a);
                    for (int k = 0; k < a.Points.Length; k++)
                    {
                        if (unnamed && k != 0 && k != a.Points.Length - 1) continue;
                        if (unnamed && ends == null)
                            ends = _items.Where(i => i.SourceLevel > 0 && i.Road.Name.Length == 0).GroupBy(i => i.Road.SourceId, StringComparer.Ordinal)
                                .ToDictionary(g => g.Key, g => new HashSet<string>(g.SelectMany(i => new[] { i.StartId, i.EndId }), StringComparer.Ordinal), StringComparer.Ordinal);
                        RoadPoint p = a.Points[k];
                        (double Dx, double Dz) da = Direction(a, k);
                        Item? best = null;
                        int bestSample = -1;
                        double bestDistance = TwinMetres;
                        for (int cx = Cell(p.X - TwinMetres); cx <= Cell(p.X + TwinMetres); cx++)
                            for (int cz = Cell(p.Z - TwinMetres); cz <= Cell(p.Z + TwinMetres); cz++)
                            {
                                if (!TrySegments((cx, cz), out var list, raisedOnly: true)) continue;
                                foreach ((Item b, int seg) in list)
                                {
                                    // Same level only: carriageways the source puts on different layers are
                                    // stacked on purpose, and tying their decks together while each layer must
                                    // clear the one below made SF's I-80 viaduct (layers 1-3) climb without end.
                                    if (b.SourceLevel <= 0 || b.SourceLevel != a.SourceLevel || b.Road.SourceId == a.Road.SourceId || !string.Equals(b.Road.Name, a.Road.Name, StringComparison.Ordinal)) continue;
                                    // Otherwise a named way continuing at a join is its own nearest
                                    // match, masking the separate carriageway straight across.
                                    if (highway &&
                                        (a.StartId == b.StartId || a.StartId == b.EndId || a.EndId == b.StartId || a.EndId == b.EndId)) continue;
                                    if (unnamed && ends![a.Road.SourceId].Overlaps(ends[b.Road.SourceId])) continue;
                                    double within = unnamed ? a.HalfWidth + b.HalfWidth + WidthMarginMetres : TwinMetres;
                                    for (int kb = seg; kb <= seg + 1; kb++)
                                    {
                                        double d = Distance(p, b.Points[kb]);
                                        if (d >= bestDistance || d >= within) continue;
                                        (double Dx, double Dz) db = Direction(b, kb);
                                        if (Math.Abs(da.Dx * db.Dx + da.Dz * db.Dz) < TwinParallel) continue;
                                        // Straight across, not ahead or behind.
                                        if (d > 1 && Math.Abs(((b.Points[kb].X - p.X) * da.Dx + (b.Points[kb].Z - p.Z) * da.Dz) / d) > TwinAcross) continue;
                                        best = b; bestSample = kb; bestDistance = d;
                                    }
                                }
                            }
                        if (best != null) (unnamed ? a.Loose : a.Twins).Add((k, best, bestSample));
                    }
                }
            }

            private static (double Dx, double Dz) Direction(Item item, int k)
            {
                RoadPoint a = item.Points[Math.Max(0, k - 1)], b = item.Points[Math.Min(item.Points.Length - 1, k + 1)];
                double dx = b.X - a.X, dz = b.Z - a.Z, l = Math.Sqrt(dx * dx + dz * dz);
                return l > 0 ? (dx / l, dz / l) : (0d, 0d);
            }

            // The state of a planned run before it was merged into a group, to put back if the group fails.
            private sealed class Saved
            {
                public Saved(int run, bool solved, List<Item> items)
                {
                    Run = run; Solved = solved;
                    Items = items.Select(i => (i, i.Ramp, i.RampStart, i.RampEnd, i.Solved, i.StartHeight, i.EndHeight, i.Crossings.ToList())).ToList();
                }
                public int Run { get; }
                public bool Solved { get; }
                public List<(Item Item, bool Ramp, double RampStart, double RampEnd, bool Solved, double StartHeight, double EndHeight, List<(Item?, int, RoadPoint, double)> Crossings)> Items { get; }
            }

            // Plans one group: the run, and every other run whose ramps or bridge pieces its ramps
            // reach (merged in as they are reached). The approach roads they share carry one profile,
            // the upper envelope of what each bridge needs. If the group cannot be planned, the runs
            // merged in go back to what they were (planned, or still to plan) and the run is left out.
            private void SolveGroup(int index, bool[] done)
            {
                var merged = new List<Saved>();
                _culprit = -1;
                _steepNow = _runSteep[index];
                string? why = SolveRun(index, _runs[index], merged);
                bool canSteepen = why != null && CanRetrySteeper(_runs[index], why);
                if (why == null)
                {
                    GiveTunnelBody(_runs[index]);
                    _runLevel[index] = _runs[index].Max(i => i.SourceLevel);
                    foreach (Saved s in merged) done[s.Run] = true;
                    return;
                }
                Unmerge(merged);
                // A tunnel network loses only the leg that cannot be planned, and is planned again.
                foreach (Item i in _runs[index].ToArray())
                    if (i.Run == index && i.Ramp) { i.Ramp = false; i.Run = -1; i.RampStart = i.RampEnd = 0; i.Solved = false; i.Steep = 0; }
                _runs[index].RemoveAll(i => i.Run != index);
                foreach (Item i in _runs[index]) i.Solved = false;
                // Steeper than the game allows only by taking over the other pass's ramp: without it (ticket-121).
                if (why.Contains(SteeperThanGameReason) && _noAbsorb.Add(index)) { SolveGroup(index, done); return; }
                // Too steep at its grade (with the bridges sharing its ramps): steeper (ticket #85).
                // (Also when planned again for a crossing found too low, ticket-128: steeper within the
                // game's limit rather than left a metre over a ramp, where the game joins the two.)
                if (canSteepen && _runSteep[index] < MaxSteep)
                {
                    _runSteep[index]++;
                    SetSteep(_runs[index], _runSteep[index]);
                    SolveGroup(index, done);
                    return;
                }
                // A run that took over the other pass's ramps and still failed: again without them (ticket-121).
                if (_tookOver.Contains(index) && _noAbsorb.Add(index))
                {
                    _runSteep[index] = 0;
                    SetSteep(_runs[index], 0);
                    SolveGroup(index, done);
                    return;
                }
                if (_coastalApproachRuns.Contains(index) && _coastalApproachFallback.Add(index))
                {
                    _runSteep[index] = 0;
                    SetSteep(_runs[index], 0);
                    SolveGroup(index, done);
                    return;
                }
                if (_outlineAttempts.Contains(index) && _withoutMotorwayOutlines.Add(index))
                {
                    _runSteep[index] = 0;
                    SetSteep(_runs[index], 0);
                    SolveGroup(index, done);
                    return;
                }
                if (Peel(index, why)) { SolveGroup(index, done); return; }
                List<Item> run = _runs[index];
                foreach (Item i in run.ToArray())
                {
                    i.Removed = true;
                    if (!_failed.ContainsKey(i.Road.Feature)) _failed.Add(i.Road.Feature, FailedReason(i.Road, why));
                }
                // The list stays (Repair tells a failed plan by its pieces left out).
            }

            // An explicit tunnel can run beneath a shallow or smoothed hill with no road or water
            // above it. Keep both portals and try for a covered interior edge within the usual grade.
            private void GiveTunnelBody(List<Item> run)
            {
                if (_explicitTunnels == null || _repairing || run.Count < 3) return;
                string source = run[0].Road.SourceId;
                if (!_explicitTunnels.Contains(source) || run.Any(i => i.Road.SourceId != source || i.Ramp || i.Crossings.Count != 0)) return;
                var nodes = run.SelectMany(i => new[] { i.StartId, i.EndId }).GroupBy(id => id)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
                string[] portals = nodes.Where(n => n.Value == 1).Select(n => n.Key).ToArray();
                if (portals.Length != 2 || nodes.Any(n => n.Value > 2)) return;
                var members = new HashSet<Item>(run);
                if (nodes.Any(n => _nodes[n.Key].Items.Count(i => !i.Removed && !members.Contains(i)) != (n.Value == 1 ? 1 : 0))
                    || portals.Any(id => _joinHeight?.ContainsKey(id) == true)) return;

                // A stretch already at tunnel depth has its mapped profile. Otherwise try an interior
                // piece near the middle of the portals, without pulling unrelated roads into the run.
                if (run.Any(i => Enumerable.Range(0, i.Points.Length).Max(k => LowestGround(i, k) + i.HeightAt(i.T[k])) >= 8d)) return;
                RoadPoint a = _nodes[portals[0]].Position, b = _nodes[portals[1]].Position;
                Item body = run.Where(i => nodes[i.StartId] == 2 && nodes[i.EndId] == 2)
                    .OrderByDescending(i => Math.Min(Distance(i.Points[i.Points.Length / 2], a), Distance(i.Points[i.Points.Length / 2], b))).First();
                double[] required = body.Required.Select((h, k) => Math.Max(h, -LowestGround(body, k) + _rules.DepthMetres)).ToArray();
                Profile trial = Profile.Of(run, members, _nodes, i => i == body ? required : i.Required, _rules.BaseOnGround, JoinsFor(run), DeadEnd);
                if (trial.Violations.Count > 0 || run.Any(i => Math.Abs(trial.Heights[i.StartId] - trial.Heights[i.EndId]) > i.BaseGrade * i.Length + 1e-6
                    || Enumerable.Range(0, i.Points.Length).Any(k => trial.Heights[i.StartId] * (1 - i.T[k]) + trial.Heights[i.EndId] * i.T[k] < i.HeightAt(i.T[k]) - 1e-6)))
                    return;

                foreach (Item i in run) { i.StartHeight = trial.Heights[i.StartId]; i.EndHeight = trial.Heights[i.EndId]; }
                _tunnelBodies[body.Road.Feature] = body;
            }

            // Puts the runs merged into a failed group back as they were (planned, or still to plan).
            private void Unmerge(List<Saved> merged)
            {
                foreach (Saved s in merged)
                {
                    foreach (var saved in s.Items)
                    {
                        Item i = saved.Item;
                        i.Run = s.Run; i.Ramp = saved.Ramp; i.RampStart = saved.RampStart; i.RampEnd = saved.RampEnd; i.Solved = saved.Solved;
                        i.StartHeight = saved.StartHeight; i.EndHeight = saved.EndHeight;
                        i.Crossings.Clear(); i.Crossings.AddRange(saved.Crossings);
                    }
                    _runs[s.Run] = s.Items.Select(x => x.Item).ToList();
                }
            }

            // Plans one run (with the runs merged into it); returns null when it is planned, else why it is left out.
            private string? SolveRun(int index, List<Item> run, List<Saved>? merged)
            {
                var members = new HashSet<Item>(run);
                Dictionary<string, double>? heights = null;
                int extensions = 0;
                var held = new HashSet<string>(StringComparer.Ordinal);
                for (int round = 0; round < MaximumRounds; round++)
                {
                    Profile profile;
                    while (true)
                    {
                        Requirements(index, run, members, heights != null, heights != null);
                        profile = Profile.Of(run, members, _nodes, i => i.Required, _rules.BaseOnGround, JoinsFor(run), DeadEnd);
                        if (profile.Violations.Count == 0) break;
                        foreach ((string node, double needed) in profile.Violations)
                        {
                            if (DeadEnd(node))
                            {
                                // A dead end the run cannot reach the ground at: its piece there is planned at
                                // the game's steepest grade (reported), and if that is still not enough the end
                                // is left in the air.
                                if (SteepenTowards(node, needed, members)) continue;
                                if (_down)
                                {
                                    // Ticket #88 (Monaco's port): a tunnel's ramp left below the ground at a dead
                                    // end is a pit the game digs as a walled cut with nothing to come out to (the
                                    // quay garage ramps of Quai Rainier 1er, 14-20 m down); the tunnel is left out.
                                    Item? last = _nodes[node].Items.FirstOrDefault(i => !i.Removed && members.Contains(i));
                                    _culprit = last?.Leg ?? -1;
                                    return "the " + _noun + " was not built: its ramp could not come back up to the ground within the grade limits at the dead end of "
                                        + (last?.Road.Feature ?? "a road") + ", where nothing else joins it (" + needed.ToString("0.0", CultureInfo.InvariantCulture) + " m short)";
                                }
                                // Ticket #99: a bridge over a creek that is not mapped as one is not left
                                // hanging in the air at a dead end; it is left out as before.
                                if (run.Any(i => i.Road.UnmappedCrossing != null && !i.Ramp))
                                {
                                    Item? last = _nodes[node].Items.FirstOrDefault(i => !i.Removed && members.Contains(i));
                                    return "the bridge was not built: its ramp could not come down to the ground within the grade limits at the dead end of "
                                        + (last?.Road.Feature ?? "a road") + ", where nothing else joins it (" + needed.ToString("0.0", CultureInfo.InvariantCulture) + " m short)";
                                }
                                _floating.Add(node);
                                foreach (Item hung in _nodes[node].Items.Where(i => !i.Removed && members.Contains(i))) _hanging.Add(hung.Road.Feature);
                                continue;
                            }
                            // A mapped highway portal can meet an already planned bridge approach.
                            // Use the supported steeper grade on the tunnel side before asking to move the bridge.
                            if (_down && _joinHeight?.ContainsKey(node) == true
                                && _nodes[node].Items.Any(i => members.Contains(i) && i.BaseGrade == MotorwayGrade)
                                && SteepenTowards(node, needed, members)) continue;
                            if (HoldJunction(node, needed, members, held)) continue;
                            string? why = Extend(index, run, members, merged, node, needed, ref extensions);
                            if (why != null)
                            {
                                // The leg whose ramp ran out here: the nearest one reaching the node.
                                _culprit = _nodes[node].Items.Where(members.Contains).OrderBy(i => i.RampAt(node)).Select(i => i.Leg).DefaultIfEmpty(-1).First();
                                return why;
                            }
                        }
                    }
                    heights = profile.Heights;
                    if (!_down) Even(run, members, heights);
                    foreach (Item i in run) { i.StartHeight = heights[i.StartId]; i.EndHeight = heights[i.EndId]; i.Solved = true; }
                    // Crossings within the run (a ramp over the viaduct it joins) and the other
                    // carriageway's deck need the heights just planned.
                    if (!Unmet(index, run, members, true)) break;
                }
                // The carriageways may still differ by a little after the last round; clearances may
                // not, beyond the margin the planned clearance and depth keep over the game's own limits
                // (a ramp rising under the deck it climbs to chases it by a little each round: SF's
                // I-80/US-101 stack was left out for 0.3 m).
                if (Unmet(index, run, members, false, SettleMetres))
                {
                    _culprit = WorstLeg(run);
                    return "the " + _noun + " was not built: its own crossings could not be cleared within the grade limits";
                }
                string? unmet = Verify(run);
                if (unmet != null) { _culprit = WorstLeg(run); return unmet; }
                // Ticket-121: a run that takes over the other pass's ramp stays within the game's steepest grade
                // (it is not built with the game's steep-slope check off; without the ramp it was left out).
                Item? absorbed = run.FirstOrDefault(Absorbed);
                if (absorbed != null && run.Any(i => i.Length > 0 && Math.Abs(i.EndHeight - i.StartHeight) / i.Length > GameSteepestGrade + 1e-6))
                {
                    _culprit = WorstLeg(run);
                    return "the " + _noun + " was not built: its ramp along " + absorbed.Road.Feature + ", which " + (_down ? "is raised on a bridge's ramp" : "goes down a tunnel's ramp")
                        + ", " + SteeperThanGameReason + " " + Percent(GameSteepestGrade) + " limit";
                }
                // A tunnel's portal (or its ramp's end) at a node where a raised piece of a bridge
                // starts joins it at that piece's height there (_joinHeight, ticket #85): the profile
                // takes it as the abutment's height, so nothing is left to check here.
                return null;
            }

            /// <summary>
            /// Ticket #87 (SF's loop ramp 385184173 lying flat at the ground, then climbing late): the
            /// profile is the lowest the requirements allow, so a ramp hugs the ground and climbs at its
            /// grade only just before what it must clear. Along each stretch of the run between
            /// junctions (nodes where other than two pieces meet, or other roads join), the height is
            /// raised to the even slope between the stretch's two ends where it is lower: a ramp climbs
            /// evenly along its mapped length, no steeper than the profile's own steepest part.
            /// </summary>
            private void Even(List<Item> run, HashSet<Item> members, Dictionary<string, double> heights)
            {
                // (A tunnel portal is an end too: the tunnel joins the bridge there at its planned height.)
                // (A carriageway levelled with its twin beside it ends a stretch too: it keeps that level.)
                bool Through(string id) => _nodes[id].Items.Count(i => !i.Removed) == 2 && _nodes[id].Items.All(i => i.Removed || (members.Contains(i) && i.Twins.Count == 0 && i.Loose.Count == 0))
                    && (_joinedElsewhere == null || !_joinedElsewhere.Contains(id));
                var done = new HashSet<Item>();
                foreach (Item start in run)
                {
                    if (done.Contains(start)) continue;
                    // Walk back to the stretch's first end, then forward along it.
                    Item item = start;
                    string from = start.StartId;
                    var guard = new HashSet<Item> { start };
                    while (Through(from))
                    {
                        Item? prev = _nodes[from].Items.FirstOrDefault(i => !i.Removed && i != item);
                        if (prev == null || !guard.Add(prev)) break;
                        from = prev.StartId == from ? prev.EndId : prev.StartId;
                        item = prev;
                    }
                    var nodes = new List<string> { from };
                    var lengths = new List<double> { 0d };
                    var stretch = new List<Item>();
                    string at = from;
                    Item? current = item;
                    while (current != null && done.Add(current))
                    {
                        stretch.Add(current);
                        at = current.StartId == at ? current.EndId : current.StartId;
                        nodes.Add(at);
                        lengths.Add(lengths[lengths.Count - 1] + current.Length);
                        if (!Through(at)) break;
                        Item c = current;
                        current = _nodes[at].Items.FirstOrDefault(i => !i.Removed && i != c);
                    }
                    // Only a stretch with a ramp on it or coming down to the ground at an end: a deck between
                    // two junctions on it keeps its profile, and a carriageway levelled with its twin too.
                    bool Ground(string id) => _nodes[id].Items.Any(i => !i.Removed && !members.Contains(i)) || DeadEnd(id);
                    // Nor one passing under another raised road: raising it there would push that road up.
                    if (nodes.Count < 3 || nodes[0] == nodes[nodes.Count - 1] || stretch.Any(i => i.Twins.Count > 0 || i.Loose.Count > 0) || stretch.Any(i => Beneath(i, members))
                        || !(stretch.Any(i => i.Ramp) || Ground(nodes[0]) || Ground(nodes[nodes.Count - 1]))) continue;
                    // Evenly in height above the ground (a ramp over a valley does not bridge it), and only
                    // where that keeps every piece within its grade.
                    double total = lengths[lengths.Count - 1];
                    double a = heights[nodes[0]] - _nodes[nodes[0]].Ground, b = heights[nodes[nodes.Count - 1]] - _nodes[nodes[nodes.Count - 1]].Ground;
                    var even = new double[nodes.Count];
                    for (int k = 0; k < nodes.Count; k++)
                        even[k] = k == 0 || k == nodes.Count - 1 ? heights[nodes[k]] : Math.Max(heights[nodes[k]], _nodes[nodes[k]].Ground + a + (b - a) * lengths[k] / total);
                    bool within = true;
                    for (int k = 0; k + 1 < nodes.Count && within; k++)
                        within = Math.Abs(even[k + 1] - even[k]) <= Math.Max(stretch[k].Grade, StreetGrade) * (lengths[k + 1] - lengths[k]) + 1e-6
                            || Math.Abs(even[k + 1] - even[k]) <= Math.Abs(heights[nodes[k + 1]] - heights[nodes[k]]) + 1e-6;
                    if (!within) continue;
                    for (int k = 1; k + 1 < nodes.Count; k++) heights[nodes[k]] = even[k];
                }
            }

            // Whether a raised piece outside the run passes over the item.
            private bool Beneath(Item item, HashSet<Item> members)
            {
                // Which pieces cross the item's course is geometry alone (the sampled curves and the
                // grid stay fixed, as for CrossingGeometry), so they are found once a piece; only
                // whether one of them is raised, planned and outside the run changes between calls.
                // (Hong Kong, 2026-11-30: this test was a fifth of the whole planning time.)
                foreach (Item q in item.Crossers ??= CrossersOf(item))
                    if (!q.Removed && !members.Contains(q) && (q.SourceLevel > 0 || q.Run >= 0)) return true;
                return false;
            }

            private Item[] CrossersOf(Item item)
            {
                var found = new List<Item>();
                var seen = new HashSet<Item>();
                for (int k = 0; k + 1 < item.Points.Length; k++)
                {
                    RoadPoint p = item.Points[k], p1 = item.Points[k + 1];
                    if (!TrySegments((Cell(p.X), Cell(p.Z)), out var list)) continue;
                    foreach ((Item q, int seg) in list)
                        if (q != item && !seen.Contains(q) && Crossing(p, p1, q.Points[seg], q.Points[seg + 1], out _, out _)) { seen.Add(q); found.Add(q); }
                }
                return found.ToArray();
            }

            /// <summary>
            /// Ticket #87 (SF's 13th Street / Mission touchdowns): a bridge reaching a junction of ground
            /// streets before it is back at the ground is first planned steeper towards it, up to the
            /// game's steepest grade (reported), so the junction stays on the ground; only if that is
            /// not enough is the junction raised and every street there ramped down (<see cref="Extend"/>).
            /// False (nothing done) where the rule does not apply or was already tried at the node.
            /// </summary>
            private bool HoldJunction(string nodeId, double needed, HashSet<Item> members, HashSet<string> held)
            {
                if (_down || held.Contains(nodeId)) return false;
                Item[] outside = _nodes[nodeId].Items.Where(i => !i.Removed && !members.Contains(i)).ToArray();
                if (outside.Length < 2 || outside.Any(i => i.SourceLevel != 0 || i.Run >= 0 || i.Fixed || i.Anchored)) return false;
                if (SteepenTowards(nodeId, needed, members)) return true;
                held.Add(nodeId);
                return false;
            }

            /// <summary>
            /// Plans the run's pieces (not its ramps) towards a node at the game's steepest grade, over
            /// the length their usual grade would need to lose the height still needed there. False
            /// when there is nothing left to steepen (or no steeper grade in these rules).
            /// </summary>
            private bool SteepenTowards(string nodeId, double needed, HashSet<Item> members)
            {
                if (MaxSteep == 0) return false;
                double usual = _nodes[nodeId].Items.Where(members.Contains).Select(i => i.BaseGrade).DefaultIfEmpty(StreetGrade).Min();
                double reach = needed / usual;
                var distance = new Dictionary<string, double>(StringComparer.Ordinal) { [nodeId] = 0d };
                var queue = new Queue<string>();
                queue.Enqueue(nodeId);
                bool any = false;
                while (queue.Count > 0)
                {
                    string id = queue.Dequeue();
                    // Only along the road coming to the node: not past a junction on the deck.
                    if (id != nodeId && _nodes[id].Items.Count(i => !i.Removed) > 2) continue;
                    foreach (Item i in _nodes[id].Items)
                    {
                        if (!members.Contains(i) || i.Removed) continue;
                        // One step at a time (twice the usual grade, then the game's steepest): each violation steps again.
                        if (i.Steep < MaxSteep) { i.Steep++; i.Held = true; any = true; }
                        string next = i.StartId == id ? i.EndId : i.StartId;
                        double d = distance[id] + i.Length;
                        if (d >= reach || (distance.TryGetValue(next, out double seen) && seen <= d)) continue;
                        distance[next] = d;
                        queue.Enqueue(next);
                    }
                }
                return any;
            }

            // The leg of the piece missing its requirement by the most.
            private static int WorstLeg(List<Item> run)
            {
                int leg = -1;
                double worst = 0;
                foreach (Item i in run)
                    for (int k = 0; k < i.Points.Length; k++)
                    {
                        double short_ = i.Required[k] - i.HeightAt(i.T[k]);
                        if (short_ > worst) { worst = short_; leg = i.Leg; }
                    }
                return leg;
            }

            // The leg of a tunnel run that could not be planned (set by SolveRun), or -1.
            private int _culprit = -1;

            // Tunnel legs: chains of a run's tunnel pieces between portals (nodes where other roads
            // meet it) and underground junctions (nodes where other than two of its pieces meet).
            private void AssignLegs(List<Item> run)
            {
                var tubes = new HashSet<Item>(run.Where(i => i.SourceLevel > 0));
                bool Break(string id) => _nodes[id].Items.Count(tubes.Contains) != 2 || _nodes[id].Items.Any(i => !i.Removed && !tubes.Contains(i));
                foreach (Item start in tubes)
                {
                    if (start.Leg >= 0) continue;
                    int leg = _legs++;
                    var chain = new List<Item> { start };
                    start.Leg = leg;
                    for (int j = 0; j < chain.Count; j++)
                        foreach (string id in new[] { chain[j].StartId, chain[j].EndId })
                        {
                            if (Break(id)) continue;
                            foreach (Item next in _nodes[id].Items)
                                if (tubes.Contains(next) && next.Leg < 0) { next.Leg = leg; chain.Add(next); }
                        }
                }
            }

            private int _legs;

            /// <summary>
            /// Leaves out the leg of a tunnel run that could not be planned (ticket #78: a joined
            /// tunnel network was lost whole for one impossible portal ramp), and every leg the run
            /// then has left with no way to the surface or ending underground where the leg was. The
            /// rest of the run stays to be planned again. False when there is nothing to leave out
            /// apart from the whole run (a bridge, a single leg, or no leg named).
            /// </summary>
            private bool Peel(int index, string why)
            {
                List<Item> run = _runs[index];
                if (!_down || _culprit < 0) return false;
                var tubes = run.Where(i => !i.Ramp && !i.Removed && i.SourceLevel > 0).ToList();
                if (!tubes.Any(i => i.Leg == _culprit) || tubes.All(i => i.Leg == _culprit)) return false;
                var gone = new List<Item>(tubes.Where(i => i.Leg == _culprit));
                var left = new HashSet<Item>(tubes.Where(i => i.Leg != _culprit));
                var cut = new HashSet<string>(gone.SelectMany(i => new[] { i.StartId, i.EndId }), StringComparer.Ordinal);
                string reason = why;
                while (true)
                {
                    // A leg ending where a left-out leg met it, with nothing else there, would end underground;
                    // a part of the network with no portal left has no way to the surface.
                    var drop = new HashSet<int>();
                    foreach (string id in cut)
                    {
                        Item[] here = _nodes[id].Items.Where(left.Contains).ToArray();
                        if (here.Length == 1 && !_nodes[id].Items.Any(i => !i.Removed && !gone.Contains(i) && !left.Contains(i))) drop.Add(here[0].Leg);
                    }
                    foreach (var part in Components(left))
                        if (!part.Any(i => new[] { i.StartId, i.EndId }.Any(id => _nodes[id].Items.Any(o => !o.Removed && !gone.Contains(o) && !left.Contains(o)))))
                            foreach (Item i in part) drop.Add(i.Leg);
                    if (drop.Count == 0) break;
                    foreach (Item i in left.Where(i => drop.Contains(i.Leg)).ToArray())
                    {
                        left.Remove(i);
                        gone.Add(i);
                        cut.Add(i.StartId); cut.Add(i.EndId);
                    }
                }
                string lost = gone.First(i => i.Leg == _culprit).Road.Feature;
                foreach (Item i in gone)
                {
                    i.Removed = true;
                    if (!_failed.ContainsKey(i.Road.Feature))
                        _failed.Add(i.Road.Feature, i.Leg == _culprit ? why : "the tunnel was not built: its part of the tunnel network has no way to the surface without " + lost + ", left out because " + why);
                }
                _runs[index] = run.Where(left.Contains).ToList();
                return _runs[index].Count > 0;
            }

            // Pieces connected through shared ends.
            private List<List<Item>> Components(HashSet<Item> items)
            {
                var seen = new HashSet<Item>();
                var result = new List<List<Item>>();
                foreach (Item start in items)
                {
                    if (!seen.Add(start)) continue;
                    var part = new List<Item> { start };
                    for (int j = 0; j < part.Count; j++)
                        foreach (string id in new[] { part[j].StartId, part[j].EndId })
                            foreach (Item next in _nodes[id].Items)
                                if (items.Contains(next) && seen.Add(next)) part.Add(next);
                    result.Add(part);
                }
                return result;
            }

            // A violated abutment: the bridge must already be above the ground where it meets other
            // roads, so the ramp carries on down every road meeting it there (through a junction too:
            // the junction is then raised, and each road leaving it ramps down to the ground). A road
            // that already carries another bridge or its ramp joins that bridge to this one: they are
            // planned together, and the road carries the higher of the two profiles.
            private string? Extend(int index, List<Item> run, HashSet<Item> members, List<Saved>? merged, string nodeId, double needed, ref int extensions)
            {
                Node node = _nodes[nodeId];
                Item[] outside = node.Items.Where(i => !i.Removed && !members.Contains(i)).ToArray();
                double grade = run.Where(i => i.StartId == nodeId || i.EndId == nodeId).Select(i => i.Grade).DefaultIfEmpty(StreetGrade).Min();
                string climb = _down
                    ? Tunnels.TooSteepReason + ": it must descend " + Metres(needed) + " below the straight line between its ends to stay under the ground, water and roads above it"
                    : TooSteepReason + ": it must climb " + Metres(needed) + " above the straight line between its ends to clear what it crosses";
                // How far the ramp has come from the nearest bridge.
                double prior = node.Items.Where(members.Contains).Select(i => i.RampAt(nodeId)).DefaultIfEmpty(0d).Min();
                // Nothing left to ramp down here: an earlier extension of this round merged it in.
                if (outside.Length == 0) return null;
                // Ticket #87: re-planning a group for a crossing found too low does not sink (raise) a
                // junction of ground streets to make room (SF's Market Street / 1st Street junction went
                // 26 m down for a garage ramp's 12.5 m under an alley); the first plan is kept instead.
                // (Bridges still may: SF's Central Freeway over I-80 was left 4 m below it otherwise.)
                if (_down && _repairing && outside.Count(i => i.SourceLevel == 0 && i.Run < 0) >= 2)
                    return climb + ", and " + LowerJunction + " where " + outside[0].Road.Feature + " meets it";
                foreach (Item g in outside)
                {
                    if (g.StartId == g.EndId)
                        return climb + ", and " + g.Road.Feature + ", which it would ramp " + (_down ? "up" : "down") + " along, is a loop";
                    // Ticket-121: a bridge's ramp passing over nothing carries the tunnel's ramp instead, from the
                    // bridge's height at its far end (it is taken over only once, and only while it stays as planned; a
                    // run that still fails with it is planned again without it).
                    if (g.Fixed && !(g.Run < 0 && _absorbable != null && !_noAbsorb.Contains(index) && _absorbable(g.Road)))
                        return climb + ", and its ramp would have to run along " + g.Road.Feature + ", which " + (_down ? "is raised on a bridge or its ramp" : "goes into a tunnel or down its ramp");
                    if (g.Fixed) _tookOver.Add(index);
                    if (g.Anchored)
                        return climb + ", and its ramp would reach " + g.Road.Feature + " before it is back at the ground (" + (_down ? "a tunnel's" : "a bridge's") + " ramp does not run along it)";
                    if (g.Run >= 0 && merged != null) continue;
                    // A ramp may start down a long approach piece when the height still needed there fits
                    // within the longest ramp: the piece comes back to the ground well before its far end.
                    // (Counting the whole piece left SF's I-80/US-101 stack out for 0.7 m still to lose.)
                    double along = Math.Min(g.Length, needed / grade);
                    if (g.SourceLevel == 0 && prior + along > MaximumRampMetres)
                        return climb + ", which at " + Percent(grade) + " needs a ramp longer than " + Metres(MaximumRampMetres) + (_down ? " along " : " down ") + g.Road.Feature;
                    if (++extensions > MaximumExtensions)
                        return climb + ", which at " + Percent(grade) + " needs ramps down more than " + MaximumExtensions.ToString(CultureInfo.InvariantCulture) + " road pieces, the last " + g.Road.Feature;
                }
                int leg = node.Items.Where(members.Contains).OrderBy(i => i.RampAt(nodeId)).Select(i => i.Leg).DefaultIfEmpty(-1).First();
                foreach (Item g in outside)
                {
                    if (g.Run >= 0 && merged != null)
                    {
                        if (g.Run != index) Merge(index, g.Run, run, members, merged);
                        continue;
                    }
                    if (g.SourceLevel == 0) g.Leg = leg;
                    // On its own (merged is null), another bridge's piece is a ramp starting afresh there.
                    if (g.Run >= 0 && g.Run != index) _borrowed.Add(g);
                    if (g.SourceLevel > 0) { g.RampStart = g.RampEnd = 0; }
                    else if (g.StartId == nodeId) { g.RampStart = prior; g.RampEnd = prior + g.Length; } else { g.RampEnd = prior; g.RampStart = prior + g.Length; }
                    if (g.SourceLevel == 0) g.Steep = _steepNow;
                    g.Run = index; g.Ramp = true;
                    members.Add(g);
                    run.Add(g);
                }
                return null;
            }

            // Another run (planned already, or still to plan) joins the group being planned.
            private void Merge(int index, int other, List<Item> run, HashSet<Item> members, List<Saved> merged)
            {
                List<Item> items = _runs[other];
                merged.Add(new Saved(other, items.Any(i => i.Solved), items));
                foreach (Item i in items)
                {
                    i.Run = index; i.Solved = false;
                    members.Add(i);
                    run.Add(i);
                }
                _runs[other] = new List<Item>();
            }
            // Fills each run piece's required heights: planned water beneath it, and where it crosses a
            // planned road (at ground level, or a bridge planned before; with withSelf also the run's own
            // lower pieces) the clearance over that road, along the stretch of the bridge over the road's
            // width. A road only running alongside (the other carriageway of a divided bridge, a frontage
            // road) does not cross it and is not beneath it.
            private void Requirements(int index, List<Item> run, HashSet<Item> members, bool withSelf, bool withTwins)
            {
                var runNodes = new HashSet<string>(run.SelectMany(i => new[] { i.StartId, i.EndId }), StringComparer.Ordinal);
                var found = new List<(Item Over, Item Beneath, int Sample, RoadPoint At, double Height, double Reach, double Need)>();
                var foundByPair = new Dictionary<(Item, Item), List<RoadPoint>>();
                foreach (Item item in run)
                {
                    item.Crossings.Clear();
                    if (_borrowed.Contains(item)) { for (int k = 0; k < item.Required.Length; k++) item.Required[k] = double.NegativeInfinity; continue; }
                    var geometry = CrossingGeometry(item);
                    bool wasWet = false;
                    for (int k = 0; k < item.Points.Length; k++)
                    {
                        RoadPoint p = item.Points[k];
                        // Water under the road or either edge of it (a bridge clears it; a tunnel, and
                        // any ramp beneath it, stays the tunnel depth under its bed). A tunnel piece
                        // stays under the ground (within Tunnels.AboveGroundMetres), but the tunnel depth only under what it
                        // passes beneath (roads, below): it enters a hillside at ground level, as with
                        // the game's own tool, and the game makes the stretch under 4-12 m of ground an
                        // open cut and the rest a tunnel. Requiring the depth from the portals on dug
                        // every approach road into a trench (ticket #75: Monaco's tunnels; Mount Horeb's
                        // drive-throughs on layer -1, whose ramps lowered a roundabout). Under the ground
                        // at the centreline: at a portal on a side slope the lower edge stands a little
                        // under the portal, and requiring it there sent the ramp down the approach road.
                        double surface = WaterSurface(item, k);
                        if (_down)
                        {
                            item.Required[k] = !double.IsNaN(surface) ? -LowestGround(item, k) + _rules.DepthMetres
                                : item.SourceLevel > 0 ? -_realGround(p.X, p.Z) - _rules.AboveGroundMetres : double.NegativeInfinity;
                            // Descending from where it joins a raised road at that road's level, it may
                            // stand above the ground as far as its grade takes it down from there.
                            if (double.IsNaN(surface) && item.SourceLevel > 0 && _fromJoin.Count > 0)
                            {
                                if (_fromJoin.TryGetValue(item.StartId, out var a)) item.Required[k] = Math.Min(item.Required[k], a.Height + item.Grade * (a.Distance + item.T[k] * item.Length));
                                if (_fromJoin.TryGetValue(item.EndId, out var b)) item.Required[k] = Math.Min(item.Required[k], b.Height + item.Grade * (b.Distance + (1 - item.T[k]) * item.Length));
                            }
                        }
                        else
                        {
                            // At sea the mapped deck clears the surface. Untagged approaches
                            // can keep freeboard if carrying deck height along the coast fails.
                            bool shoreApproach = _rules == GradeRules.Roads && item.SourceLevel == 0 && surface == 0 && _water!.HasSea;
                            if (shoreApproach) _coastalApproachRuns.Add(index);
                            shoreApproach = shoreApproach && _coastalApproachFallback.Contains(index);
                            if (shoreApproach && !_water!.IsSeaAt(p.X, p.Z) && _realGround(p.X, p.Z) >= -WaterSpread.WetMetres)
                                surface = double.NaN;
                            item.Required[k] = double.IsNaN(surface) ? double.NegativeInfinity
                                : surface + (shoreApproach ? ChannelGiveWay.FreeboardMetres : _rules.WaterClearanceMetres);
                        }
                        if (!double.IsNaN(surface) && !wasWet) item.Crossings.Add((null, k, p, _sign * surface));
                        wasWet = !double.IsNaN(surface);
                        if (geometry[k] is not { } crossings) continue;
                        foreach ((Item q, double tq, RoadPoint at, double sine) in crossings)
                        {
                            if (q.Removed) continue;
                            bool self = members.Contains(q);
                            // A crossing found too low after planning counts whatever the rules below say.
                            bool forced = _forced.Count > 0 && _forced.Contains((item, q));
                            if (!forced && (self ? !withSelf || _borrowed.Contains(q) : !Beneath(q))) continue;
                            if (!forced && !(self ? Above(item, q, item.T[k], tq) : Clears(item, q, item.T[k], tq))) continue;
                            bool touches = runNodes.Contains(q.StartId) || runNodes.Contains(q.EndId);
                            double within = item.HalfWidth + q.HalfWidth + (touches ? 0d : WidthMarginMetres);
                            if (!forced && touches && NearJunction(at, q, runNodes, within)) continue;
                            if (!foundByPair.TryGetValue((item, q), out var earlier))
                                foundByPair.Add((item, q), earlier = new List<RoadPoint>());
                            else if (earlier.Any(p => Distance(p, at) < 1d)) continue;
                            earlier.Add(at);
                            double height = q.Run < 0 ? _ground(at.X, at.Z) : q.HeightAt(tq);
                            // Ticket-121 (Monaco's Boulevard du Ténao under its own bridge): a tunnel passing
                            // under a bridge where it stands elevated (8 m or more up) needs the clearance under
                            // its deck, not the tunnel depth under the ground beneath it; staying under the
                            // ground is required anyway (Tunnels.AboveGroundMetres).
                            double need = forced ? _forcedNeed : _clearance;
                            if (_down && q.Fixed && q.Run < 0)
                            {
                                double real = q.Road.HeightAt(tq);
                                if (real - _realGround(at.X, at.Z) >= Clearance.ElevatedMetres) { height = -real; need = _rules.ClearanceMetres; }
                            }
                            // Along the bridge, the road beneath is wider the more slanted the crossing.
                            found.Add((item, q, k, at, height, within / Math.Max(sine, 0.25), need));
                            item.Crossings.Add((q, k, at, height));
                        }
                    }
                }
                // The clearance over each crossed road, on the crossing piece and the pieces next to it.
                // A tunnel needs its depth along the whole piece passing under a road: the game makes a
                // tunnel of an edge only when it is deep enough at both ends and the middle.
                foreach (var c in found)
                    foreach (Item i in new[] { c.Over }.Concat(_nodes[c.Over.StartId].Items).Concat(_nodes[c.Over.EndId].Items).Distinct())
                    {
                        if (!members.Contains(i) || _borrowed.Contains(i)) continue;
                        for (int k = 0; k < i.Points.Length; k++)
                            // (Not where less than the tunnel depth is needed: under a deck.)
                            if (Distance(i.Points[k], c.At) <= c.Reach || RequiresTunnelThrough(i, c.Over, c.Need))
                                i.Required[k] = Math.Max(i.Required[k], c.Height + c.Need);
                    }
                // An approach starting on a mapped over-crossing can run along its outside
                // carriageway. Fit the whole width while the solver can still extend its ramp.
                if (_motorwayMainlines != null && !_withoutMotorwayOutlines.Contains(index))
                {
                    var crossed = new HashSet<Item>(found.Where(c => c.Over.SourceLevel > 0 && c.Over.Road.UnmappedCrossing == null
                            && c.Over.BaseGrade != MotorwayGrade && c.Beneath.SourceLevel == 0
                            && _motorwayMainlines.Contains(c.Beneath.Road.SourceId))
                        .Select(c => c.Beneath));
                    if (crossed.Count > 0)
                        foreach (Item item in run.Where(i => i.SourceLevel == 0 && i.BaseGrade != MotorwayGrade && !_borrowed.Contains(i)))
                            foreach (var (sample, mainline, at) in MotorwayOverlaps(item))
                                if (!mainline.Removed && mainline.Run < 0 && crossed.Contains(mainline)
                                    && !runNodes.Contains(mainline.StartId) && !runNodes.Contains(mainline.EndId))
                                {
                                    double height = _ground(at.X, at.Z) + GameClearanceMetres;
                                    if (height <= item.Required[sample]) continue;
                                    item.Required[sample] = height;
                                    _outlineAttempts.Add(index);
                                }
                }
                // The other carriageway of a divided road beside it: at least as high, and no lower than
                // planned before, so the two only rise until they get one profile.
                if (!withTwins) return;
                foreach (Item item in run)
                    foreach ((int k, Item twin, int kb) in item.Twins)
                        if (members.Contains(twin) && twin.Solved && item.Solved && !_borrowed.Contains(twin) && !_borrowed.Contains(item))
                            item.Required[k] = Math.Max(item.Required[k], Math.Max(twin.HeightAt(twin.T[kb]), item.HeightAt(item.T[k])));
            }

            private List<(int Sample, Item Mainline, RoadPoint At)> MotorwayOverlaps(Item item)
            {
                if (_motorwayOverlaps.TryGetValue(item, out var cached)) return cached;
                var overlaps = new List<(int Sample, Item Mainline, RoadPoint At)>();
                _motorwayOverlaps.Add(item, overlaps);
                for (int k = 0; k < item.Points.Length; k++)
                {
                    RoadPoint p = item.Points[k];
                    (double ix, double iz) = Direction(item, k);
                    var nearest = new Dictionary<Item, (double Distance, RoadPoint At)>();
                    for (int x = Cell(p.X - item.HalfWidth); x <= Cell(p.X + item.HalfWidth); x++)
                    for (int z = Cell(p.Z - item.HalfWidth); z <= Cell(p.Z + item.HalfWidth); z++)
                    {
                        if (!TrySegments((x, z), out var cell)) continue;
                        foreach (var (q, segment) in cell)
                        {
                            if (q.SourceLevel != 0 || !_motorwayMainlines!.Contains(q.Road.SourceId)) continue;
                            RoadPoint a = q.Points[segment], b = q.Points[segment + 1];
                            double dx = b.X - a.X, dz = b.Z - a.Z;
                            double length = dx * dx + dz * dz, along = ix * dx + iz * dz;
                            if (length < 1e-9 || along * along < TwinParallel * TwinParallel * length) continue;
                            double t = Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / length));
                            var at = new RoadPoint(a.X + t * dx, a.Z + t * dz);
                            double distance = Distance(p, at);
                            if (distance <= item.HalfWidth + q.HalfWidth && (!nearest.TryGetValue(q, out var current) || distance < current.Distance))
                                nearest[q] = (distance, at);
                        }
                    }
                    foreach (var pair in nearest) overlaps.Add((k, pair.Key, pair.Value.At));
                }
                return overlaps;
            }

            private bool RequiresTunnelThrough(Item item, Item crossing, double clearance)
            {
                if (!_down || item != crossing || clearance < _clearance) return false;
                // At a fixed highway portal the deck's height is already shared with the road
                // into the tunnel. Apply clearance around the crossing, leaving room to descend.
                return item.BaseGrade != MotorwayGrade || _joinHeight == null
                    || !_joinHeight.ContainsKey(item.StartId) && !_joinHeight.ContainsKey(item.EndId);
            }
            // A road beneath: a ground-level road not raised on any ramp, or a piece of a bridge planned before.
            // For tunnels "beneath" is above: a ground road, a bridge or its ramp (counted at the ground
            // under it, which only adds depth), or a tunnel planned before. A tunnel is never beneath a bridge.
            private bool Beneath(Item q) => q.Run < 0 ? q.SourceLevel == 0 && (_down || !q.Fixed) : q.Solved;

            // Of two crossing pieces of one run, the one on the higher level (else the later bridge
            // piece) goes over. Two ramps (ground-level roads raised to meet a bridge) crossing each
            // other are both at ground level in the source: neither is planned over the other.
            // A ramp crossing a bridge piece (one of the two at ground level in the source) goes over it
            // where the last solve already has it higher: a ramp climbing to an upper deck passes over a
            // lower deck it meets high up. Ordering such pairs by level alone made the lower deck clear
            // the climbing ramp, the upper deck then clear the lower one, and so on (SF's I-80/US-101
            // stack climbed 33.6 m, then 55.6 m with longer ramps).
            private static bool Above(Item item, Item q, double ti, double tq)
            {
                if (RampMeetsBridge(item, q)) return item.HeightAt(ti) > q.HeightAt(tq);
                return item.SourceLevel != q.SourceLevel ? item.SourceLevel > q.SourceLevel : item.SourceLevel > 0 && (item.Order, item.Sub).CompareTo((q.Order, q.Sub)) > 0;
            }

            private static bool RampMeetsBridge(Item item, Item q) =>
                (item.SourceLevel == 0) != (q.SourceLevel == 0) && item.Solved && q.Solved && item.Run >= 0 && q.Run >= 0;

            // Whether a piece must clear a road beneath it from another run: a ground-level road, or a
            // planned piece on a lower level (a bridge piece also over another bridge on its own level,
            // planned before it). A ramp passes under the bridges and beside the ramps of other runs,
            // unless it already stands higher where they cross (see Above).
            private static bool Clears(Item item, Item q, double ti, double tq)
            {
                if (q.Run < 0) return true;
                if (RampMeetsBridge(item, q)) return item.HeightAt(ti) > q.HeightAt(tq);
                return item.SourceLevel > q.SourceLevel || (item.SourceLevel == q.SourceLevel && item.SourceLevel > 0);
            }

            private bool NearJunction(RoadPoint p, Item q, HashSet<string> runNodes, double within)
            {
                return runNodes.Contains(q.StartId) && Distance(p, _nodes[q.StartId].Position) < JunctionKeepOutMetres + within
                    || runNodes.Contains(q.EndId) && Distance(p, _nodes[q.EndId].Position) < JunctionKeepOutMetres + within;
            }

            // The highest planned water surface under the road or its edges at sample k, or NaN.
            private double WaterSurface(Item item, int k)
            {
                if (_water == null) return double.NaN;
                var samples = item.WaterSurfaces ??= new double?[item.Points.Length];
                return samples[k] ?? (samples[k] = SampleWaterSurface(item, k)).Value;
            }

            private double SampleWaterSurface(Item item, int k)
            {
                WaterPlan water = _water!;
                RoadPoint p = item.Points[k];
                RoadPoint q = item.Points[Math.Min(k + 1, item.Points.Length - 1)], o = item.Points[Math.Max(k - 1, 0)];
                double dx = q.X - o.X, dz = q.Z - o.Z, l = Math.Sqrt(dx * dx + dz * dz);
                double nx = l > 0 ? -dz / l * item.HalfWidth : 0, nz = l > 0 ? dx / l * item.HalfWidth : 0;
                double best = double.NaN;
                // Ticket #99: the deck of a bridge where none is mapped is elevated over its whole piece (the
                // game builds a piece elevated only when both ends and the middle stand 8 m up; a raised
                // piece is solid to the game's water), over the water and the dry stream channels within the
                // footprint a raised road would block (WaterCrossings.RaisedFootprintMetres) and, past them,
                // over the ground to the end of the piece the plan extended that far.
                if (!_down && item.Road.UnmappedCrossing != null && l > 0)
                {
                    best = WaterCrossings.Beside(water, p, nx / item.HalfWidth, nz / item.HalfWidth, WaterCrossings.KeepElevatedReach(item.HalfWidth), _realGround, out double beside) != 0
                        && !double.IsNaN(beside) ? beside : _realGround(p.X, p.Z);
                }
                SampleAt(p.X, p.Z);
                SampleAt(p.X + nx, p.Z + nz);
                SampleAt(p.X - nx, p.Z - nz);
                return best;

                void SampleAt(double x, double z)
                {
                    if (!water.IsWaterAt(x, z)) return;
                    double surface = water.SeedSurfaceAt(x, z);
                    if (double.IsNaN(surface)) surface = water.IsSeaAt(x, z) ? 0d : _realGround(x, z);
                    if (double.IsNaN(best) || surface > best) best = surface;
                }
            }

            // The lowest plan ground (real height) under the road or either edge of it at sample k: a
            // tunnel stays its depth under it across its whole width (the game measures the elevation
            // at both edges, NetCompositionHelpers.GetElevationFlags). The plan ground is the carved
            // terrain, so under water it is the bed.
            private double LowestGround(Item item, int k)
            {
                var samples = item.LowestTerrain ??= new double?[item.Points.Length];
                if (samples[k].HasValue) return samples[k].GetValueOrDefault();
                RoadPoint p = item.Points[k];
                RoadPoint q = item.Points[Math.Min(k + 1, item.Points.Length - 1)], o = item.Points[Math.Max(k - 1, 0)];
                double dx = q.X - o.X, dz = q.Z - o.Z, l = Math.Sqrt(dx * dx + dz * dz);
                double nx = l > 0 ? -dz / l * item.HalfWidth : 0, nz = l > 0 ? dx / l * item.HalfWidth : 0;
                double height = Math.Min(_realGround(p.X, p.Z), Math.Min(_realGround(p.X + nx, p.Z + nz), _realGround(p.X - nx, p.Z - nz)));
                samples[k] = height;
                return height;
            }

            private bool Unmet(int index, List<Item> run, HashSet<Item> members, bool withTwins, double tolerance = ToleranceMetres)
            {
                Requirements(index, run, members, true, withTwins);
                foreach (Item i in run)
                    for (int k = 0; k < i.Points.Length; k++)
                        if (i.Required[k] > i.HeightAt(i.T[k]) + tolerance) return true;
                return false;
            }
            private string? Verify(List<Item> run)
            {
                foreach (Item i in run)
                    for (int k = 0; k < i.Points.Length; k++)
                        if (i.Required[k] > i.HeightAt(i.T[k]) + SettleMetres)
                            return _down
                                ? "the tunnel was not built: it could not be lowered " + Metres(i.Required[k] - i.HeightAt(i.T[k])) + " deeper where it passes under"
                                : "the bridge was not built: it could not be raised " + Metres(i.Required[k] - i.HeightAt(i.T[k])) + " higher where it crosses";
                return null;
            }

            /// <summary>The outcome of a road that gets a note: Approximated, but a Forced road stays Forced (its strongest signal).</summary>
            private static Outcome Noted(Outcome before) => before == Outcome.Forced ? Outcome.Forced : Outcome.Approximated;

            public void UpdateReport(List<ReportEntry> report)
            {
                var kept = new HashSet<string>(_items.Where(i => !i.Removed && _failed.ContainsKey(i.Road.Feature)).Select(i => i.Road.Feature), StringComparer.Ordinal);
                for (int i = 0; i < report.Count; i++)
                {
                    ReportEntry e = report[i];
                    if (e.Outcome == Outcome.Skipped) continue;
                    string earlier = e.Reason.Length > 0 ? "; " + e.Reason : string.Empty;
                    if (_failed.TryGetValue(e.Feature, out string? why))
                        report[i] = kept.Contains(e.Feature)
                            ? new ReportEntry(Noted(e.Outcome), e.Feature, "part of it was left out: " + why + earlier, e.Count)
                            : new ReportEntry(Outcome.Skipped, e.Feature, why, e.Count);
                    else if (_rampFeatures.Contains(e.Feature))
                        report[i] = new ReportEntry(Noted(e.Outcome), e.Feature, (_down ? Tunnels.RampReason : RampReason) + earlier, e.Count);
                    if (_steepNotes.TryGetValue(e.Feature, out var steep) && report[i].Outcome != Outcome.Skipped)
                        report[i] = new ReportEntry(steep.Forced ? Outcome.Forced : report[i].Outcome == Outcome.Forced ? Outcome.Forced : Outcome.Approximated, e.Feature,
                            report[i].Reason + (report[i].Reason.Length > 0 ? "; " : string.Empty) + steep.Note, e.Count);
                    if (_low.TryGetValue(e.Feature, out string? low) && report[i].Outcome != Outcome.Skipped)
                        report[i] = new ReportEntry(Noted(report[i].Outcome), e.Feature, report[i].Reason + (report[i].Reason.Length > 0 ? "; " : string.Empty) + low, e.Count);
                    // Review of 2026-12-01: an end left in the air at a dead end was planned on without a word.
                    if (_hanging.Contains(e.Feature) && report[i].Outcome != Outcome.Skipped)
                        report[i] = new ReportEntry(Noted(report[i].Outcome), e.Feature, report[i].Reason + (report[i].Reason.Length > 0 ? "; " : string.Empty) + HangingEndNote, e.Count);
                    if (report[i].Outcome != Outcome.Skipped && _tunnelBodies.TryGetValue(e.Feature, out Item? body) && !body.Removed
                        && Enumerable.Range(0, body.Points.Length).All(k => LowestGround(body, k) + body.HeightAt(body.T[k]) >= _rules.DepthMetres - 1e-6))
                        report[i] = new ReportEntry(report[i].Outcome == Outcome.Built ? Outcome.Approximated : report[i].Outcome, e.Feature,
                            report[i].Reason + (report[i].Reason.Length > 0 ? "; " : string.Empty)
                            + "the mapped tunnel was lowered to " + Metres(_rules.DepthMetres) + " of cover along an interior piece, keeping both portals connected", e.Count);
                    if (_levelledDecks.Contains(e.Feature) && report[i].Outcome != Outcome.Skipped)
                        report[i] = new ReportEntry(report[i].Outcome == Outcome.Built ? Outcome.Approximated : report[i].Outcome, e.Feature,
                            report[i].Reason + (report[i].Reason.Length > 0 ? "; " : string.Empty) + "its elevation was raised to align the profiles of the separate carriageways", e.Count);
                }
            }

            /// <summary>
            /// Pieces not planned here in plan order, then each bridge's (tunnel's) pieces, ramps
            /// included, lowest level (shallowest tunnel) first. Heights and elevations are real again:
            /// a tunnel's level and elevations are negative.
            /// </summary>
            public List<RoadSubmission> Submissions()
            {
                // The constructor appends pieces in input order, with consecutive parts in curve order.
                var result = _items.Where(i => i.Run < 0 && !i.Removed).Select(i => i.Road).ToList();
                foreach (Item i in _items.Where(i => i.Run >= 0 && !i.Removed).OrderBy(i => _runLevel[i.Run]))
                {
                    RoadSubmission s = i.Road;
                    s.Level = (int)_sign * Math.Max(1, _runLevel[i.Run]);
                    s.StartHeightMetres = _sign * i.StartHeight;
                    s.EndHeightMetres = _sign * i.EndHeight;
                    // Where a tunnel joins a raised road at its level, it takes that road's elevation (ticket #85).
                    s.StartElevationMetres = Elevation(i.StartId, i.StartHeight);
                    s.EndElevationMetres = Elevation(i.EndId, i.EndHeight);
                    s.Crossings = i.Crossings.Select(c => new RoadCrossing(c.Beneath?.Road.PieceId ?? RoadCrossing.Water, c.Beneath?.Road.Feature ?? RoadCrossing.Water,
                        c.At.X, c.At.Z, _sign * i.HeightAt(i.T[c.Sample]), _sign * c.BeneathHeight)).ToArray();
                    result.Add(s);
                }
                return result;
            }
        }

        /// <summary>
        /// One solve of a run's heights: over a base line between its abutments (the ends where it
        /// meets other roads), extra height where the requirements need it, falling off by at most
        /// each piece's grade per metre. An abutment the extra height cannot reach zero at is a violation.
        /// </summary>
        private sealed class Profile
        {
            public List<(string Node, double Needed)> Violations { get; } = new List<(string, double)>();
            public Dictionary<string, double> Heights { get; } = new Dictionary<string, double>(StringComparer.Ordinal);
            /// <summary>The most extra height any requirement needs above the base line, for the reasons.</summary>
            public double Deepest { get; private set; }

            /// <param name="baseOnGround">The base line is the ground at each node, not the line between abutments (<see cref="GradeRules.BaseOnGround"/>).</param>
            /// <param name="joins">Nodes where the run joins a road of the other pass at that road's level (ticket #85), with the height there; else the ground.</param>
            /// <param name="deadEnd">Nodes held at the ground though nothing else joins the run there (ticket #87).</param>
            public static Profile Of(List<Item> run, HashSet<Item> members, Dictionary<string, Node> nodes, Func<Item, double[]> required, bool baseOnGround = false,
                IReadOnlyDictionary<string, double>? joins = null, Func<string, bool>? deadEnd = null)
            {
                double G(string id) => joins != null && joins.TryGetValue(id, out double h) ? h : nodes[id].Ground;
                var profile = new Profile();
                var adjacency = new Dictionary<string, List<(string To, double Length, double Grade)>>(StringComparer.Ordinal);
                foreach (Item i in run)
                {
                    Link(i.StartId, i.EndId, i);
                    Link(i.EndId, i.StartId, i);
                }
                void Link(string a, string b, Item i)
                {
                    if (!adjacency.TryGetValue(a, out var list)) adjacency.Add(a, list = new List<(string, double, double)>());
                    list.Add((b, i.Length, FalloffGrade(i)));
                }
                var abutments = new HashSet<string>(adjacency.Keys.Where(id => nodes[id].Items.Any(i => !i.Removed && !members.Contains(i)) || (deadEnd != null && deadEnd(id))), StringComparer.Ordinal);

                // Base line: between the two nearest abutments, by distance along the run.
                var baseHeight = new Dictionary<string, double>(StringComparer.Ordinal);
                if (abutments.Count >= 2 && !baseOnGround)
                {
                    string[] sources = abutments.ToArray();
                    var nearest = NearestAbutments(adjacency, sources);
                    foreach (string id in adjacency.Keys)
                    {
                        if (abutments.Contains(id)) { baseHeight[id] = G(id); continue; }
                        nearest.TryGetValue(id, out var near);
                        baseHeight[id] = near.First == 0 ? G(id)
                            : near.Second == 0 ? G(sources[near.First - 1])
                            : (G(sources[near.First - 1]) * near.SecondDistance + G(sources[near.Second - 1]) * near.FirstDistance)
                                / Math.Max(1e-9, near.FirstDistance + near.SecondDistance);
                    }
                }
                else foreach (string id in adjacency.Keys) baseHeight[id] = G(id);

                // Lower bounds on the extra height at each node from the requirements of each piece.
                var lower = adjacency.Keys.ToDictionary(id => id, id => 0d, StringComparer.Ordinal);
                var violated = new Dictionary<string, double>(StringComparer.Ordinal);
                void Violate(string id, double needed) => violated[id] = Math.Max(needed, violated.TryGetValue(id, out double v) ? v : 0d);
                foreach (Item i in run)
                {
                    double[] r = required(i);
                    bool aFixed = abutments.Contains(i.StartId), bFixed = abutments.Contains(i.EndId);
                    double ba = baseHeight[i.StartId], bb = baseHeight[i.EndId];
                    // The piece's two bounds are kept here and written once after its samples: the
                    // largest is the same in any order, and a lookup by node id a sample was most of this loop's time.
                    double atStart = lower[i.StartId], atEnd = i.EndId == i.StartId ? atStart : lower[i.EndId];
                    bool loop = i.EndId == i.StartId;
                    for (int k = 0; k < r.Length; k++)
                    {
                        if (double.IsNegativeInfinity(r[k])) continue;
                        double t = i.T[k];
                        double extra = r[k] - (ba + (bb - ba) * t);
                        if (extra <= ToleranceMetres) continue;
                        profile.Deepest = Math.Max(profile.Deepest, extra);
                        if (aFixed && bFixed) { Violate(t < 0.5 ? i.StartId : i.EndId, extra); continue; }
                        if (aFixed)
                        {
                            if (t < 1e-6) Violate(i.StartId, extra);
                            else atEnd = Math.Max(atEnd, extra / t);
                        }
                        else if (bFixed)
                        {
                            if (1 - t < 1e-6) Violate(i.EndId, extra);
                            else atStart = Math.Max(atStart, extra / (1 - t));
                        }
                        else
                        {
                            atStart = Math.Max(atStart, extra);
                            atEnd = Math.Max(atEnd, extra);
                        }
                    }
                    if (loop) lower[i.StartId] = Math.Max(atStart, atEnd);
                    else { lower[i.StartId] = atStart; lower[i.EndId] = atEnd; }
                }

                // Extra height falls off from each raised node by the grade per metre (largest first).
                var extraHeight = new Dictionary<string, double>(lower, StringComparer.Ordinal);
                var queue = new SortedSet<(double Value, string Id)>(Comparer<(double, string)>.Create((x, y) =>
                {
                    int c = y.Item1.CompareTo(x.Item1);
                    return c != 0 ? c : string.CompareOrdinal(x.Item2, y.Item2);
                }));
                foreach (var pair in extraHeight) if (pair.Value > 0) queue.Add((pair.Value, pair.Key));
                while (queue.Count > 0)
                {
                    var top = queue.Min;
                    queue.Remove(top);
                    if (abutments.Contains(top.Id)) continue;
                    foreach ((string to, double length, double grade) in adjacency[top.Id])
                    {
                        double candidate = top.Value - grade * length;
                        if (candidate <= extraHeight[to] + 1e-9) continue;
                        queue.Remove((extraHeight[to], to));
                        extraHeight[to] = candidate;
                        queue.Add((candidate, to));
                    }
                }
                foreach (string a in abutments)
                    if (extraHeight[a] > ToleranceMetres) Violate(a, extraHeight[a]);
                foreach (var pair in violated) profile.Violations.Add((pair.Key, pair.Value));
                foreach (string id in adjacency.Keys)
                    profile.Heights[id] = abutments.Contains(id) ? G(id) : baseHeight[id] + extraHeight[id];
                return profile;
            }

            // Ticket #87: an abutment is held at its height while the profile misses it by up to the
            // tolerance, which on a piece steepened to the game's steepest grade (towards a dead end or
            // a street junction) came out just over it (SF's Geneva Avenue, 20.06% over 46 m): such a
            // piece falls off by that much less, so the steepening never forces a road.
            private static double FalloffGrade(Item i) => i.Held && i.Length > 0 ? Math.Max(i.BaseGrade, Math.Min(i.Grade, i.Steepest - ToleranceMetres / i.Length)) : i.Grade;

        }

        // The nearest two distinct sources at each node, in input order on ties. Source indices are
        // one-based so zero indicates that no abutment can reach a node.
        internal static Dictionary<string, (int First, double FirstDistance, int Second, double SecondDistance)> NearestAbutments(
            Dictionary<string, List<(string To, double Length, double Grade)>> adjacency, IReadOnlyList<string> sources)
        {
            var nearest = new Dictionary<string, (int First, double FirstDistance, int Second, double SecondDistance)>(StringComparer.Ordinal);
            var queue = new SortedSet<(double Distance, int Source, string Node)>(Comparer<(double Distance, int Source, string Node)>.Create((a, b) =>
            {
                int c = a.Distance.CompareTo(b.Distance);
                if (c != 0) return c;
                c = a.Source.CompareTo(b.Source);
                return c != 0 ? c : string.CompareOrdinal(a.Node, b.Node);
            }));
            for (int i = 0; i < sources.Count; i++) queue.Add((0d, i + 1, sources[i]));
            // Upper bound on rounding along paths through this network. Without a near tie, a
            // third source cannot overtake either of the two nearer sources along a common suffix.
            double rounding = adjacency.Count * adjacency.Values.Sum(links => links.Sum(link => link.Length)) * 8e-16;
            while (queue.Count > 0)
            {
                var top = queue.Min;
                queue.Remove(top);
                nearest.TryGetValue(top.Node, out var found);
                if (found.First == top.Source || found.Second == top.Source) continue;
                if (found.First == 0)
                    nearest[top.Node] = (top.Source, top.Distance, 0, 0d);
                else if (found.Second == 0)
                    nearest[top.Node] = (found.First, found.FirstDistance, top.Source, top.Distance);
                else
                {
                    if ((top.Source < found.First && top.Distance - found.FirstDistance <= rounding)
                        || (top.Source < found.Second && top.Distance - found.SecondDistance <= rounding))
                        return WithAllDistances();
                    continue;
                }
                foreach (var link in adjacency[top.Node])
                {
                    double distance = top.Distance + link.Length;
                    if (!double.IsInfinity(distance)) queue.Add((distance, top.Source, link.To));
                }
            }
            return nearest;

            // Rounding a slightly longer path to a tie can promote an earlier abutment. Use
            // every source's distances in that case, as in the original single-source search.
            Dictionary<string, (int First, double FirstDistance, int Second, double SecondDistance)> WithAllDistances()
            {
                var all = new Dictionary<string, (int First, double FirstDistance, int Second, double SecondDistance)>(StringComparer.Ordinal);
                for (int i = 0; i < sources.Count; i++)
                    foreach (var pair in Distances(sources[i]))
                    {
                        if (double.IsInfinity(pair.Value)) continue;
                        all.TryGetValue(pair.Key, out var best);
                        if (best.First == 0 || pair.Value < best.FirstDistance)
                            all[pair.Key] = (i + 1, pair.Value, best.First, best.FirstDistance);
                        else if (best.Second == 0 || pair.Value < best.SecondDistance)
                            all[pair.Key] = (best.First, best.FirstDistance, i + 1, pair.Value);
                    }
                return all;
            }

            Dictionary<string, double> Distances(string from)
            {
                var distance = new Dictionary<string, double>(StringComparer.Ordinal) { [from] = 0 };
                var queue = new SortedSet<(double, string)>(Comparer<(double, string)>.Create((x, y) =>
                {
                    int c = x.Item1.CompareTo(y.Item1);
                    return c != 0 ? c : string.CompareOrdinal(x.Item2, y.Item2);
                })) { (0d, from) };
                while (queue.Count > 0)
                {
                    var top = queue.Min;
                    queue.Remove(top);
                    foreach ((string to, double length, _) in adjacency[top.Item2])
                    {
                        double d = top.Item1 + length;
                        if (distance.TryGetValue(to, out double known) && known <= d) continue;
                        if (distance.ContainsKey(to)) queue.Remove((known, to));
                        distance[to] = d;
                        queue.Add((d, to));
                    }
                }
                return distance;
            }
        }

        // Whether segment p1-p2 crosses segment q1-q2 (p1 inclusive, p2 exclusive), where along
        // q1-q2 (fraction f) and at what angle (its sine).
        private static bool Crossing(RoadPoint p1, RoadPoint p2, RoadPoint q1, RoadPoint q2, out double f, out double sine)
        {
            f = 0; sine = 0;
            double rx = p2.X - p1.X, rz = p2.Z - p1.Z, sx = q2.X - q1.X, sz = q2.Z - q1.Z;
            double denominator = rx * sz - rz * sx;
            double lr = Math.Sqrt(rx * rx + rz * rz), ls = Math.Sqrt(sx * sx + sz * sz);
            if (lr <= 0 || ls <= 0 || Math.Abs(denominator) < 1e-9 * lr * ls) return false;
            double qx = q1.X - p1.X, qz = q1.Z - p1.Z;
            double u = (qx * sz - qz * sx) / denominator; // along p1-p2
            double v = (qx * rz - qz * rx) / denominator; // along q1-q2
            if (u < 0 || u >= 1 || v < 0 || v > 1) return false;
            f = v;
            sine = Math.Abs(denominator) / (lr * ls);
            return true;
        }

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static string Metres(double v) => v.ToString("0.0", CultureInfo.InvariantCulture) + " m";

        private static string Percent(double grade) => (grade * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
    }

    /// <summary>
    /// What grade separation plans with: the height over roads and water, the depth under them, how
    /// far a tunnel may stand above the ground where nothing is above it, and the steepest ramp.
    /// The roads and tracks use <see cref="Roads"/>; the Paths Layer its own (the game's pathways
    /// have half the roads' elevation limit).
    /// </summary>
    internal sealed class GradeRules
    {
        public static readonly GradeRules Roads = new GradeRules("Roads", Bridges.RoadClearanceMetres, Bridges.WaterClearanceMetres, Tunnels.DepthMetres, Tunnels.AboveGroundMetres, null, false, false, Bridges.GameSteepestGrade);

        /// <summary>The tracks: the roads' rules without the steeper fallback (a train's steepest grade is not known offline).</summary>
        public static readonly GradeRules Tracks = new GradeRules("Rail", Bridges.RoadClearanceMetres, Bridges.WaterClearanceMetres, Tunnels.DepthMetres, Tunnels.AboveGroundMetres, null, false, false);

        public GradeRules(string title, double clearanceMetres, double waterClearanceMetres, double depthMetres, double aboveGroundMetres, double? grade, bool anchorBeneath, bool baseOnGround, double? steepestGrade = null)
        {
            SteepestGrade = steepestGrade;
            BaseOnGround = baseOnGround;
            Title = title; ClearanceMetres = clearanceMetres; WaterClearanceMetres = waterClearanceMetres; DepthMetres = depthMetres;
            AboveGroundMetres = aboveGroundMetres; Grade = grade; AnchorBeneath = anchorBeneath;
        }

        /// <summary>The Layer, for the progress lines.</summary>
        public string Title { get; }
        /// <summary>A raised piece's surface above the surface of a road or track it crosses.</summary>
        public double ClearanceMetres { get; }
        /// <summary>A raised piece's surface above planned water.</summary>
        public double WaterClearanceMetres { get; }
        /// <summary>A lowered piece's surface below the ground, water bed or road surface above it, where something is above it.</summary>
        public double DepthMetres { get; }
        /// <summary>How far a lowered piece may stand above the ground where nothing is above it.</summary>
        public double AboveGroundMetres { get; }
        /// <summary>The steepest extra climb per metre for every planned piece; null: by road type (motorways 5%, others 8%).</summary>
        public double? Grade { get; }
        /// <summary>The pieces of another network beneath are never used as ramps: a ramp reaching one fails with the reason.</summary>
        public bool AnchorBeneath { get; }
        /// <summary>
        /// Heights are planned over the ground at each node rather than over the straight line between
        /// a run's abutments: in a branched network with many portals (Monaco's footway tunnels) the
        /// line between each node's two nearest abutments jumps from node to node and made 30-40% ramps.
        /// </summary>
        public bool BaseOnGround { get; }
        /// <summary>
        /// The steepest grade a bridge or tunnel that cannot climb (descend) in time at its own grade
        /// may be planned with before it is left out (ticket #85); null: no fallback.
        /// </summary>
        public double? SteepestGrade { get; }
    }
}
