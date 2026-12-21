using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Roads;

namespace WorldEngine.Core.Import
{
    /// <summary>What the pairing needs to know about a source road beyond its road pieces.</summary>
    internal sealed class CarriagewayFacts
    {
        public CarriagewayFacts(RoadClass roadClass, int? lanes, bool grade, bool link, int level = 0, bool minorService = false, string reference = "")
        {
            Class = roadClass; Lanes = lanes; Grade = grade; Link = link; Level = level; MinorService = minorService; Reference = reference;
        }

        /// <summary>A parking aisle, driveway, drive-through or emergency access (OpenStreetMap service=*).</summary>
        public bool MinorService { get; }

        /// <summary>The bridge's level (above 0), the tunnel's (below 0), or 0 at ground level.</summary>
        public int Level { get; }

        /// <summary>A link road (a ramp or slip road, OpenStreetMap "*_link"): never paired.</summary>
        public bool Link { get; }

        public RoadClass Class { get; }
        public bool Highway => Class == RoadClass.Motorway || Class == RoadClass.MotorwayLink || DividedTrunk;
        public bool DividedTrunk { get; set; }
        public string Reference { get; }
        /// <summary>Car lanes of the one-way road as tagged, null when not tagged.</summary>
        public int? Lanes { get; }
        /// <summary>A bridge or tunnel (planned at ground level for now): never paired.</summary>
        public bool Grade { get; }
    }

    /// <summary>
    /// Divided roads: the two one-way carriageways of one road, side by side in opposite
    /// directions, become one two-way road on their centreline where the road catalogue has a
    /// two-way type with the same lanes per direction (or the nearest narrower). Runs once, before
    /// the junction clean-up, so the short cross-links between carriageways never look like
    /// junctions that are too close: they become one junction on the merged road.
    /// </summary>
    /// <remarks>
    /// All the numbers of the rule are here:
    /// <list type="bullet">
    /// <item>Carriageways are a pair when they run opposite ways (within <see cref="MaximumAngleDegrees"/>),
    /// carry the same name where both have one, have classes at most one step apart, are both
    /// highways or both not, and run within <see cref="RecognitionMeters"/> of each other for at least
    /// <see cref="MinimumPairLengthMeters"/>.</item>
    /// <item>A pair is merged where its centrelines are at most the two-way type's width plus
    /// <see cref="MedianAllowanceMeters"/> apart (both carriageways then lie on or just beside the
    /// merged road's surface). Wider medians, such as most motorways, stay two one-way roads.</item>
    /// <item>Junctions on either carriageway closer together along the merged road than the two-way
    /// type's width become one junction: a cross street meets the merged road once.</item>
    /// <item>A pair whose ends do not face each other stays two one-way roads. A ramp (a motorway or
    /// trunk link) ends a merged stretch where it leaves; on a motorway it keeps the pair apart.</item>
    /// <item>A service road left shorter than the collapse distance by the merge is left out.</item>
    /// <item>Curves follow the centreline within <see cref="FitToleranceMeters"/>.</item>
    /// </list>
    /// Pairing is local: carriageways are followed along one road between its ends, once, with no
    /// network-wide search and no retries.
    /// </remarks>
    internal static class DividedRoads
    {
        public const double MaximumAngleDegrees = 30d;
        public const double RecognitionMeters = 60d;
        private const double ReplacementRouteMeters = 150d;
        /// <summary>A merged street keeps a wider type that fits this share of its length; its shorter stretches use a narrower one.</summary>
        private const double MostOfStreet = 0.8d;
        public const double MinimumPairLengthMeters = 50d;

        // How far from a bridge or tunnel end a merged ground junction keeps the 10 m move limit: about the ramp
        // a street needs to climb to a deck at its usual grade.
        private const double DeckRampMeters = 100d;
        public const double MedianAllowanceMeters = 8d;
        public const double FitToleranceMeters = 1.5d;
        public const string MergedReason = "pieces of it merged with its opposite carriageway into one two-way road";
        private const string ShortServiceReason = "its piece meeting a divided road was left out: merging the carriageways left it too short to build";
        private const string MedianReason = "its piece between the two carriageways of a divided road was left out where they were merged";
        private const int SamplesPerPiece = 8;
        /// <summary>Why a stretch was not merged across separate interchange junctions.</summary>
        public const string ForeignJoinReason = "it would join separate junctions at an interchange";
        private const string JunctionCapReason = "it would move a generalised street junction past the cap at the end of the stretch";
        private const string JunctionCapLeftReason = "it would move a generalised street junction past the cap";
        private const string RaisedRefusalPrefix = "a raised merge proposal was refused because ";
        private const string RaisedMoveLimitReason = "its junction could not fit the two decks while keeping road end moves within 20 m along the street and 10 m sideways";

        private static readonly double Cos = Math.Cos(MaximumAngleDegrees * Math.PI / 180d);
        private static readonly double RaisedPairCos = Math.Cos(45d * Math.PI / 180d);

        public sealed class Result
        {
            public Result(List<(RoadSubmission Road, RoadTypeChoice Choice)> pieces, int merged, int left, IReadOnlyDictionary<string, int>? leftBecause = null,
                IReadOnlyDictionary<string, RoadPoint[]>? junctionOrigins = null, HashSet<string>? keepCarriageways = null,
                IReadOnlyList<string>? highwayMergeReasons = null)
            {
                Pieces = pieces; Merged = merged; Left = left;
                LeftBecause = leftBecause ?? new Dictionary<string, int>();
                JunctionOrigins = junctionOrigins;
                KeepCarriageways = keepCarriageways;
                HighwayMergeReasons = highwayMergeReasons ?? Array.Empty<string>();
            }
            /// <summary>Why pairs were left as two one-way roads, with counts (for the progress log).</summary>
            public IReadOnlyDictionary<string, int> LeftBecause { get; }
            public List<(RoadSubmission Road, RoadTypeChoice Choice)> Pieces { get; }
            public int Merged { get; }
            public IReadOnlyList<string> HighwayMergeReasons { get; }
            public int Left { get; }
            public IReadOnlyDictionary<string, RoadPoint[]>? JunctionOrigins { get; }
            public HashSet<string>? KeepCarriageways { get; }
        }

        public static Result Merge(IReadOnlyList<(RoadSubmission Road, RoadTypeChoice Choice)> pieces,
            IReadOnlyDictionary<string, CarriagewayFacts>? facts, RoadCatalogue catalogue, List<ReportEntry> report,
            IReadOnlyDictionary<RoadSubmission, RoadPoint[]>? sourceLines = null, HashSet<string>? restrictedJunctions = null,
            HashSet<string>? viaWays = null, HashSet<string>? keepCarriageways = null, IReadOnlyDictionary<string, RoadPoint[]>? junctionOrigins = null,
            HighwayFallback? fallback = null)
        {
            if (facts == null) return new Result(pieces.ToList(), 0, 0);
            var work = new Work(pieces, facts, catalogue, sourceLines: sourceLines, restrictedJunctions: restrictedJunctions,
                viaWays: viaWays, keepCarriageways: keepCarriageways, junctionOrigins: junctionOrigins, fallback: fallback);
            work.Run();
            work.UpdateReport(report);
            return new Result(work.Output(), work.Merged, work.Left, work.LeftBecause,
                sourceLines == null && junctionOrigins == null ? null : work.JunctionOrigins,
                sourceLines == null ? null : work.KeepCarriageways, work.HighwayMergeReasons);
        }

        /// <summary>
        /// Raised decks closer than this between their surfaces (or overlapping) are too close for the
        /// game. (SF 2141335f, ticket #84: raised highway pieces overlapping the deck beside them by 4-6 m
        /// were refused 82%, 2-4 m 53%, 0-2 m 23%, touching 27%, apart 7%.)
        /// </summary>
        public const double RaisedGapMeters = 1d;
        /// <summary>Raised decks are merged only where they stay too close for at least this long (a fork under about 15 degrees).</summary>
        public const double RaisedMinimumMeters = 50d;
        /// <summary>A stretch end this close to a node of the carriageway moves to the node instead of cutting a piece.</summary>
        public const double RaisedSnapMeters = 12d;
        /// <summary>Both raised street runs must be at least this long: a shorter one is a bridge on its own, not an elevated carriageway.</summary>
        public const double RaisedShortestDeckMeters = 100d;
        private const int RaisedRounds = 8;
        /// <summary>How far past a merged stretch a road passing under one deck only still refuses the merge.</summary>
        private const double UnderReachMeters = 100d;

        /// <summary>
        /// Raised carriageways too close to build both (ticket #90, decision of 2026-11-13): two one-way
        /// bridge pieces on one level, of opposite directions (the two decks of one freeway) or of
        /// the same direction (a deck splitting in two, two merging, ramps side by side), whose
        /// surfaces overlap or lie closer than <see cref="RaisedGapMeters"/> for at least
        /// <see cref="RaisedMinimumMeters"/>, become one raised road through that stretch: two-way
        /// with each direction's lanes (capped at the catalogue's widest two-way highway), or one-way
        /// with the lanes summed (capped at its widest one-way). The stretch ends where the gap
        /// becomes buildable: pieces are cut there, so a split or merge moves out to where the decks
        /// part. Roads meeting either carriageway meet the merged one, from their own side. The
        /// merged road keeps the first carriageway's source, so the bridge plan gives it one height.
        /// Nothing on a bridge is merged with a road on another level.
        /// </summary>
        public static Result MergeRaised(IReadOnlyList<(RoadSubmission Road, RoadTypeChoice Choice)> pieces,
            IReadOnlyDictionary<string, CarriagewayFacts>? facts, RoadCatalogue catalogue, List<ReportEntry> report, HighwayFallback? fallback = null)
        {
            if (facts == null) return new Result(pieces.ToList(), 0, 0);
            var notes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var built = new HashSet<string>(StringComparer.Ordinal);
            List<(RoadSubmission Road, RoadTypeChoice Choice)> current = pieces.ToList();
            int merged = 0;
            var highwayMergeReasons = new List<string>();
            Work? last = null;
            var cutIds = new HashSet<string>(StringComparer.Ordinal);
            // Each round merges pairs whose pieces no earlier merge of the round touched; the next
            // round sees the merged roads' junctions as they now are.
            for (int round = 1; round <= RaisedRounds; round++)
            {
                // Cut where decks start and stop being too close (a deck merged last round included).
                current = new Work(current, facts, catalogue, raised: true, fallback: fallback).CutWhereTooClose(cutIds);
                last = new Work(current, facts, catalogue, raised: true, round: round, notes: notes, built: built, fallback: fallback);
                last.Run();
                current = last.Output();
                merged += last.Merged;
                highwayMergeReasons.AddRange(last.HighwayMergeReasons);
                if (last.Merged == 0) break;
            }
            last!.UpdateReport(report);
            return new Result(current, merged, last.Left, last.LeftBecause, highwayMergeReasons: highwayMergeReasons);
        }

        private sealed class Piece
        {
            public Piece(int index, RoadSubmission road, RoadTypeChoice choice, CarriagewayFacts? facts)
            {
                Index = index; Road = road; Choice = choice; Facts = facts;
                StartId = road.StartEndpoint; EndId = road.EndEndpoint;
                A = road.Start; B = road.Control1; C = road.Control2; D = road.End;
            }
            public int Index { get; }
            public RoadSubmission Road { get; }
            public RoadTypeChoice Choice { get; }
            public CarriagewayFacts? Facts { get; }
            public string StartId { get; set; }
            public string EndId { get; set; }
            public RoadPoint A { get; set; }
            public RoadPoint B { get; set; }
            public RoadPoint C { get; set; }
            public RoadPoint D { get; set; }
            public bool Removed { get; set; }
            public bool Changed { get; set; }
            public bool Eligible { get; set; }
            public Chain? Chain { get; set; }
            public int ChainIndex { get; set; }
            public RoadPoint[]? SourceLine { get; set; }

            public RoadPoint StartDirection => Unit(A, B, C, D);
            public RoadPoint EndDirection => Unit(D, C, B, A, -1);

            public void MoveEnd(string oldId, string newId, RoadPoint to)
            {
                if (StartId == oldId) { B = new RoadPoint(B.X + to.X - A.X, B.Z + to.Z - A.Z); A = to; StartId = newId; Changed = true; }
                if (EndId == oldId) { C = new RoadPoint(C.X + to.X - D.X, C.Z + to.Z - D.Z); D = to; EndId = newId; Changed = true; }
            }
        }

        /// <summary>One carriageway followed along its road: pieces end to end in travel order.</summary>
        private sealed class Chain
        {
            public Chain(int id, List<Piece> pieces)
            {
                Id = id; Pieces = pieces;
                Nodes.Add(pieces[0].StartId);
                NodeS.Add(0);
                Points.Add(pieces[0].A);
                PointPiece.Add(0);
                S.Add(0);
                for (int i = 0; i < pieces.Count; i++)
                {
                    Piece p = pieces[i];
                    RoadPoint[]? line = p.SourceLine;
                    int samples = line == null ? SamplesPerPiece : line.Length - 1;
                    for (int k = 1; k <= samples; k++)
                    {
                        RoadPoint q = line == null ? Evaluate(p.A, p.B, p.C, p.D, k / (double)samples) : k == samples ? p.D : line[k];
                        S.Add(S[S.Count - 1] + Distance(Points[Points.Count - 1], q));
                        Points.Add(q);
                        PointPiece.Add(i);
                    }
                    Nodes.Add(p.EndId);
                    NodeS.Add(S[S.Count - 1]);
                    NodeSamples.Add(Points.Count - 1);
                }
            }
            public int Id { get; }
            public List<Piece> Pieces { get; }
            /// <summary>Node i is the start of piece i; the last node is the end of the last piece.</summary>
            public List<string> Nodes { get; } = new List<string>();
            public List<double> NodeS { get; } = new List<double>();
            public List<int> NodeSamples { get; } = new List<int> { 0 };
            /// <summary>Samples along the chain, with NodeSamples indexing the junctions.</summary>
            public List<RoadPoint> Points { get; } = new List<RoadPoint>();
            public List<int> PointPiece { get; } = new List<int>();
            public List<double> S { get; } = new List<double>();
            public RoadPoint Node(int i) => Points[NodeSamples[i]];
            public RoadPoint DirectionAt(int sample)
            {
                int a = Math.Min(sample, Points.Count - 2);
                return Unit(Points[a], Points[a + 1]);
            }
        }

        private sealed class Cluster
        {
            public Cluster(double s) { S = s; }
            public double S { get; set; }
            public List<string> Members { get; } = new List<string>();
            public List<double> MemberS { get; } = new List<double>();
            public RoadPoint Position { get; set; }
            public bool MoveLimited { get; set; }
            public string Id { get; set; } = string.Empty;
        }

        private sealed class Work
        {
            private readonly List<Piece> _pieces = new List<Piece>();
            private readonly Dictionary<string, List<Piece>> _nodes = new Dictionary<string, List<Piece>>(StringComparer.Ordinal);
            private readonly RoadCatalogue _catalogue;
            private readonly List<Chain> _chains = new List<Chain>();
            private readonly List<(double Key, Piece Piece)> _added = new List<(double, Piece)>();
            private readonly Dictionary<string, List<string>> _notes;
            private readonly HashSet<string> _builtByMerge;
            private int _nextId;
            // Raised mode (MergeRaised): one-way bridge pieces too close to the one beside them.
            private readonly bool _raised;
            private readonly int _round;
            private readonly bool _surface;
            private readonly HashSet<string>? _restrictedJunctions;
            private readonly HashSet<string>? _viaWays;
            private readonly HighwayFallback? _fallback;
            public HashSet<string> KeepCarriageways { get; } = new HashSet<string>(StringComparer.Ordinal);
            private readonly Dictionary<string, RoadPoint[]> _sourcePositions = new Dictionary<string, RoadPoint[]>(StringComparer.Ordinal);
            public IReadOnlyDictionary<string, RoadPoint[]> JunctionOrigins => _sourcePositions;

            public Work(IReadOnlyList<(RoadSubmission Road, RoadTypeChoice Choice)> pieces, IReadOnlyDictionary<string, CarriagewayFacts> facts, RoadCatalogue catalogue,
                bool raised = false, int round = 0, Dictionary<string, List<string>>? notes = null, HashSet<string>? built = null,
                IReadOnlyDictionary<RoadSubmission, RoadPoint[]>? sourceLines = null, HashSet<string>? restrictedJunctions = null,
                HashSet<string>? viaWays = null, HashSet<string>? keepCarriageways = null, IReadOnlyDictionary<string, RoadPoint[]>? junctionOrigins = null,
                HighwayFallback? fallback = null)
            {
                _catalogue = catalogue;
                _raised = raised; _round = round;
                _surface = sourceLines != null;
                _restrictedJunctions = restrictedJunctions;
                _viaWays = viaWays;
                _fallback = fallback;
                if (junctionOrigins != null)
                    foreach (var entry in junctionOrigins) _sourcePositions.Add(entry.Key, entry.Value);
                _notes = notes ?? new Dictionary<string, List<string>>(StringComparer.Ordinal);
                _builtByMerge = built ?? new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < pieces.Count; i++)
                {
                    facts.TryGetValue(pieces[i].Road.SourceId, out CarriagewayFacts? f);
                    var p = new Piece(i, pieces[i].Road, pieces[i].Choice, f);
                    if (sourceLines != null && sourceLines.TryGetValue(p.Road, out RoadPoint[] line)) p.SourceLine = line;
                    // (Raised: a two-way deck merged in an earlier round too: a one-way deck beside it joins it.)
                    p.Eligible = f != null && (raised ? f.Grade && f.Level > 0 && (p.Choice.Best.OneWay || MergedRaised(p)) : !f.Grade && !f.Link && p.Choice.Best.OneWay) && p.StartId != p.EndId
                        && !OnBoundary(p.StartId) && !OnBoundary(p.EndId);
                    if (_surface) p.Eligible = p.Eligible && p.SourceLine != null && SurfaceStreets.IsSurface(f!);
                    if (f?.Highway == true && fallback?.Includes(p.Road.SourceId) != true
                        || (_surface && _viaWays?.Contains(p.Road.SourceId) == true)
                        || keepCarriageways?.Contains(p.Road.SourceId) == true) p.Eligible = false;
                    if (_surface)
                    {
                        _sourcePositions[p.StartId] = new[] { p.A };
                        _sourcePositions[p.EndId] = new[] { p.D };
                    }
                    _pieces.Add(p);
                    Incident(p.StartId).Add(p);
                    Incident(p.EndId).Add(p);
                }
            }

            public int Merged { get; private set; }
            public List<string> HighwayMergeReasons { get; } = new List<string>();
            public int Left { get; private set; }

            private List<Piece> Incident(string id)
            {
                if (!_nodes.TryGetValue(id, out List<Piece>? list)) _nodes.Add(id, list = new List<Piece>());
                return list;
            }

            public void Run()
            {
                BuildChains();
                // Raised: the two decks of one road first, then decks of one direction side by side.
                foreach ((Chain a, Chain b, bool same) in CandidatePairs().OrderBy(p => p.Item3))
                    MergePair(a, b, same);
            }

            // A carriageway continues through a node into the one piece that leaves it straight on,
            // when that piece is the only one entering straight on: the same road, followed as far
            // as it goes unambiguously.
            private void BuildChains()
            {
                var next = new Dictionary<Piece, Piece>();
                var previous = new Dictionary<Piece, Piece>();
                foreach (Piece p in _pieces.Where(x => x.Eligible))
                {
                    Piece[] onward = Incident(p.EndId).Where(q => q != p && q.Eligible && q.StartId == p.EndId && Continues(p, q)).ToArray();
                    if (onward.Length != 1) continue;
                    Piece q1 = onward[0];
                    Piece[] into = Incident(q1.StartId).Where(r => r != q1 && r.Eligible && r.EndId == q1.StartId && Continues(r, q1)).ToArray();
                    if (into.Length != 1) continue;
                    next[p] = q1; previous[q1] = p;
                }
                var seen = new HashSet<Piece>();
                IEnumerable<Piece> starts = _pieces.Where(p => p.Eligible && !previous.ContainsKey(p)).Concat(_pieces.Where(p => p.Eligible));
                foreach (Piece start in starts)
                {
                    if (seen.Contains(start)) continue;
                    var list = new List<Piece>();
                    for (Piece? p = start; p != null && seen.Add(p); p = next.TryGetValue(p, out Piece? n) ? n : null) list.Add(p);
                    var chain = new Chain(_chains.Count, list);
                    for (int i = 0; i < list.Count; i++) { list[i].Chain = chain; list[i].ChainIndex = i; }
                    _chains.Add(chain);
                }
            }

            // A raised carriageway carries on through any straight-on node on its level (a deck's name
            // or class may change there: SF's unnamed Central Freeway pieces).
            private bool Continues(Piece p, Piece q) =>
                (_raised ? p.Facts!.Level == q.Facts!.Level && p.Choice.Best.OneWay == q.Choice.Best.OneWay
                    : _surface ? SurfaceStreets.SameStreet(p.Road, q.Road, p.Facts!, q.Facts!)
                    : p.Road.Name == q.Road.Name && p.Facts!.Class == q.Facts!.Class) && Dot(p.EndDirection, q.StartDirection) >= Cos;

            // Chains running the opposite way within the recognition distance for long enough,
            // with matching names and similar classes; each pair once.
            private IEnumerable<(Chain, Chain, bool)> CandidatePairs()
            {
                double cell = RecognitionMeters;
                var grid = new Dictionary<(long, long), List<(Chain Chain, int Segment)>>();
                foreach (Chain c in _chains)
                    for (int i = 0; i + 1 < c.Points.Count; i++)
                    {
                        RoadPoint p = c.Points[i], q = c.Points[i + 1];
                        for (long x = Cell(Math.Min(p.X, q.X), cell); x <= Cell(Math.Max(p.X, q.X), cell); x++)
                            for (long z = Cell(Math.Min(p.Z, q.Z), cell); z <= Cell(Math.Max(p.Z, q.Z), cell); z++)
                            {
                                if (!grid.TryGetValue((x, z), out var list)) grid.Add((x, z), list = new List<(Chain, int)>());
                                list.Add((c, i));
                            }
                    }

                // Raised: within the closeness bound (see RaisedBound) for the minimum length, either way.
                double reach = _raised ? 0 : RecognitionMeters, needed = _raised ? RaisedMinimumMeters : MinimumPairLengthMeters;
                var overlap = new Dictionary<(int, int, bool), double>();
                if (_surface) needed = 12d;
                foreach (Chain a in _chains)
                    for (int i = 0; i + 1 < a.Points.Count; i++)
                    {
                        RoadPoint p = a.Points[i], dir = a.DirectionAt(i);
                        double step = a.S[i + 1] - a.S[i];
                        long cx = Cell(p.X, cell), cz = Cell(p.Z, cell);
                        var counted = new HashSet<(int, bool)>();
                        for (long dx = -1; dx <= 1; dx++)
                            for (long dz = -1; dz <= 1; dz++)
                            {
                                if (!grid.TryGetValue((cx + dx, cz + dz), out var list)) continue;
                                foreach ((Chain b, int segment) in list)
                                {
                                    if (b.Id <= a.Id) continue;
                                    if (_surface && !Pairable(a.Pieces[0], b.Pieces[0])) continue;
                                    double dot = Dot(dir, b.DirectionAt(segment));
                                    bool same = dot >= Cos;
                                    if (!same && dot > -Cos) continue;
                                    if (same && !_raised) continue;
                                    if (counted.Contains((b.Id, same))) continue;
                                    double limit = _raised ? RaisedBound(a.Pieces[a.PointPiece[i + 1]], b.Pieces[b.PointPiece[segment + 1]]) : reach;
                                    if (DistanceToSegment(p, b.Points[segment], b.Points[segment + 1]) > limit) continue;
                                    counted.Add((b.Id, same));
                                    overlap[(a.Id, b.Id, same)] = (overlap.TryGetValue((a.Id, b.Id, same), out double v) ? v : 0) + step;
                                }
                            }
                    }

                foreach (var pair in overlap.Where(o => o.Value >= needed).OrderBy(o => o.Key.Item1).ThenBy(o => o.Key.Item2).ThenBy(o => o.Key.Item3))
                {
                    Chain a = _chains[pair.Key.Item1], b = _chains[pair.Key.Item2];
                    if (Pairable(a.Pieces[0], b.Pieces[0])) yield return (a, b, pair.Key.Item3);
                }
            }

            private bool Pairable(Piece a, Piece b) =>
                _surface ? SurfaceStreets.SameStreet(a.Road, b.Road, a.Facts!, b.Facts!)
                : _raised
                    ? a.Facts!.Level == b.Facts!.Level
                        && a.Choice.Best.Highway == b.Choice.Best.Highway && (a.Choice.Best.OneWay || b.Choice.Best.OneWay)
                    : a.Road.Name == b.Road.Name
                        && Math.Abs((int)a.Facts!.Class - (int)b.Facts!.Class) <= 1
                        && a.Choice.Best.Highway == b.Choice.Best.Highway;

            // Raised decks closer than this between centrelines are too close for the game.
            private static double RaisedBound(Piece a, Piece b) => (a.Choice.Best.WidthMeters + b.Choice.Best.WidthMeters) / 2d + RaisedGapMeters;

            private void MergePair(Chain a, Chain b, bool same = false)
            {
                // Raised: a merged two-way deck leads; a one-way deck beside it adds its lanes on its side.
                if (_raised && a.Pieces[0].Choice.Best.OneWay && !b.Pieces[0].Choice.Best.OneWay) { Chain t = a; a = b; b = t; }
                if (_surface)
                {
                    MergeSurfacePair(a, b);
                    return;
                }
                bool swap = false, reverse = false;
                (RoadType? type, RoadTypeChoice? choice) = _raised ? RaisedType(a.Pieces[0], b.Pieces[0], same, out swap, out reverse) : TwoWayType(a.Pieces[0], b.Pieces[0]);
                if (swap) { Chain t = a; a = b; b = t; }
                if (type == null || choice == null) { Leave(same ? "no one-way road type matches" : "no two-way road type matches"); return; }
                // A short street bridge on its own (a canal bridge beside its twin, Amsterdam) is not an
                // elevated carriageway: merging it moved its ends among the streets at either end and
                // left bridges out that were built before. Highway decks are merged however short
                // (SF's US 101 link 25337748 leaves the Central Freeway on a short raised run).
                if (_raised && !type.Highway && Math.Min(a.NodeS[a.NodeS.Count - 1], b.NodeS[b.NodeS.Count - 1]) < RaisedShortestDeckMeters) { Leave("a short bridge, not an elevated carriageway"); return; }
                double bound = _raised ? (a.Pieces.Max(p => p.Choice.Best.WidthMeters) + b.Pieces.Max(p => p.Choice.Best.WidthMeters)) / 2d + RaisedGapMeters
                    : type.WidthMeters + MedianAllowanceMeters;
                double collapse = type.WidthMeters;

                bool[] aPaired = PairedPieces(a, b, bound, same), bPaired = PairedPieces(b, a, bound, same);
                int merges = 0, refused = 0;
                foreach ((int i0, int i1) in Stretches(aPaired, a))
                {
                    // The other carriageway's paired stretch alongside: nodes projected onto this one.
                    double s0 = a.NodeS[i0], s1 = a.NodeS[i1 + 1];
                    (int j0, int j1)? best = null;
                    double bestOverlap = 0;
                    foreach ((int j0, int j1) in Stretches(bPaired, b))
                    {
                        double lo = Project(a, b.Node(same ? j0 : j1 + 1)), hi = Project(a, b.Node(same ? j1 + 1 : j0));
                        double o = Math.Min(hi, s1) - Math.Max(lo, s0);
                        if (o > bestOverlap) { bestOverlap = o; best = (j0, j1); }
                    }
                    if (best == null) { refused++; Leave("the other carriageway is not alongside"); continue; }

                    // Trim to ends that face each other: a's start node with b's end node, a's end
                    // node with b's start node (start with start, end with end for one direction),
                    // each within the collapse distance along a.
                    int aStart = i0, aEnd = i1 + 1, bStart = best.Value.j0, bEnd = best.Value.j1 + 1;
                    if (!Facing(a, ref aStart, ref aEnd, b, ref bStart, ref bEnd, collapse, same)) { refused++; Leave("the ends do not match"); continue; }
                    // A junction that would join different roads' junctions (ticket #119) shortens the
                    // stretch past it, or splits it there, and the rest is tried again.
                    var tries = new Stack<(int, int, int, int)>();
                    tries.Push((aStart, aEnd, bStart, bEnd));
                    while (tries.Count > 0)
                    {
                        (int as0, int ae0, int bs0, int be0) = tries.Pop();
                        if (!Facing(a, ref as0, ref ae0, b, ref bs0, ref be0, collapse, same)) { refused++; Leave("the ends do not match"); continue; }
                        string? why = TryMerge(a, as0, ae0, b, bs0, be0, type, choice, bound, collapse, out (int Where, int Left, int Right) split, same, reverse);
                        if (why == null) { merges++; continue; }
                        if (why == RaisedMoveLimitReason)
                        {
                            if (TryNarrowerRaisedMerge(a, as0, ae0, b, bs0, be0, type, choice, bound, same, reverse))
                            {
                                merges++;
                                continue;
                            }
                            foreach (Piece p in a.Pieces.Skip(as0).Take(ae0 - as0).Concat(b.Pieces.Skip(bs0).Take(be0 - bs0)))
                                Note(p.Road.Feature, RaisedRefusalPrefix + why);
                        }
                        else if (why != ForeignJoinReason && why != JunctionCapReason) { refused++; Leave(why); continue; }
                        var next = new List<(int, int, int, int)>();
                        if (split.Where < 0) next.Add((as0 + 1, ae0, same ? bs0 + 1 : bs0, same ? be0 : be0 - 1));
                        else if (split.Where > 0) next.Add((as0, ae0 - 1, same ? bs0 : bs0 + 1, same ? be0 - 1 : be0));
                        else
                        {
                            // Both sides of a junction in the middle, each trimmed to face again.
                            next.Add((split.Right, ae0, bs0, be0));
                            next.Add((as0, split.Left, bs0, be0));
                        }
                        next.RemoveAll(t => t.Item1 >= t.Item2 || t.Item3 >= t.Item4);
                        if (next.Count == 0) { refused++; Leave(why); }
                        foreach (var t in next) tries.Push(t);
                    }
                }
                if (merges == 0 && refused == 0) Leave(_raised ? "not too close along a whole piece" : "too far apart for the two-way road type");
                Merged += merges;
            }

            private bool TryNarrowerRaisedMerge(Chain a, int aStart, int aEnd, Chain b, int bStart, int bEnd,
                RoadType type, RoadTypeChoice choice, double bound, bool same, bool reverse)
            {
                foreach (RoadType narrower in choice.NarrowerAlternatives)
                {
                    if (narrower.ForwardLanes > type.ForwardLanes || narrower.BackwardLanes > type.BackwardLanes) continue;
                    int as0 = aStart, ae0 = aEnd, bs0 = bStart, be0 = bEnd;
                    if (!Facing(a, ref as0, ref ae0, b, ref bs0, ref be0, narrower.WidthMeters, same)) continue;
                    var narrowerChoice = new RoadTypeChoice(narrower, choice.NarrowerAlternatives.Where(t => t.WidthMeters < narrower.WidthMeters
                        && t.ForwardLanes <= type.ForwardLanes && t.BackwardLanes <= type.BackwardLanes));
                    if (TryMerge(a, as0, ae0, b, bs0, be0, narrower, narrowerChoice, bound, narrower.WidthMeters, out _, same, reverse) != null)
                        continue;
                    foreach (Piece p in a.Pieces.Skip(as0).Take(ae0 - as0).Concat(b.Pieces.Skip(bs0).Take(be0 - bs0)))
                        Note(p.Road.Feature, "the raised merge uses " + narrower.PrefabId + " to stay within the road end move limits");
                    return true;
                }
                return false;
            }

            private void MergeSurfacePair(Chain a, Chain b)
            {
                if (a.Pieces.Any(p => p.Changed || p.Removed) || b.Pieces.Any(p => p.Changed || p.Removed))
                {
                    if (!Rebase(a, out Chain? currentA) || !Rebase(b, out Chain? currentB))
                    { Leave("already merged elsewhere"); return; }
                    a = currentA!;
                    b = currentB!;
                }
                int aStart = 0, aEnd = a.Pieces.Count, bStart = 0, bEnd = b.Pieces.Count;
                if (!Facing(a, ref aStart, ref aEnd, b, ref bStart, ref bEnd, StreetScores.MaximumEndMove, false))
                { Leave("the ends do not match"); return; }
                // A divided run gets one choice, using both directions' lane tags along the run.
                int lanesA = TypicalLanes(a, aStart, aEnd), lanesB = TypicalLanes(b, bStart, bEnd);
                RoadClass roadClass = (RoadClass)Math.Min((int)a.Pieces[aStart].Facts!.Class, (int)b.Pieces[bStart].Facts!.Class);
                RoadTypeChoice? choice = _catalogue.Find(roadClass, RoadDirection.TwoWay, Math.Max(lanesA, lanesB));
                if (choice == null) { Leave("no two-way road type matches"); return; }
                // Mapped as two carriageways, the street has a median: each type, the narrower ones
                // included, is taken in its median twin of the same width where the catalogue has one.
                choice = new RoadTypeChoice(MedianTwin(choice.Best), choice.NarrowerAlternatives.Select(MedianTwin).Distinct());
                RoadType type = choice.Best;
                double bound = Math.Min(type.WidthMeters + MedianAllowanceMeters, 2 * StreetScores.MaximumEndMove);
                var aLine = a.Points.GetRange(a.NodeSamples[aStart], a.NodeSamples[aEnd] - a.NodeSamples[aStart] + 1);
                var bLine = b.Points.GetRange(b.NodeSamples[bStart], b.NodeSamples[bEnd] - b.NodeSamples[bStart] + 1);
                if (aLine.Any(p => Distance(p, NearestPoint(bLine, p)) > bound)
                    || bLine.Any(p => Distance(p, NearestPoint(aLine, p)) > bound)
                    || Distance(aLine[0], bLine[bLine.Count - 1]) > bound
                    || Distance(aLine[aLine.Count - 1], bLine[0]) > bound)
                {
                    KeepCarriageways.UnionWith(a.Pieces.Skip(aStart).Take(aEnd - aStart).Concat(b.Pieces.Skip(bStart).Take(bEnd - bStart))
                        .Select(p => p.Road.SourceId));
                    Leave("the whole carriageway pair does not fit one two-way road");
                    return;
                }
                string? why = TryMerge(a, aStart, aEnd, b, bStart, bEnd, type,
                    choice, bound, Math.Min(type.WidthMeters, StreetScores.MaximumEndMove), out _);
                if (why == null) Merged++; else Leave(why);

                bool Rebase(Chain old, out Chain? current)
                {
                    List<Piece> pieces = old.Pieces.SkipWhile(p => p.Removed).Reverse().SkipWhile(p => p.Removed).Reverse().ToList();
                    current = null;
                    if (pieces.Count == 0 || pieces.Any(p => p.Removed || p.StartId == p.EndId)) return false;
                    if (pieces.Zip(pieces.Skip(1), (p, q) => p.EndId == q.StartId).Any(joined => !joined)) return false;
                    current = new Chain(old.Id, pieces);
                    return true;
                }
            }

            private static int TypicalLanes(Chain chain, int start, int end) =>
                Enumerable.Range(start, end - start).GroupBy(i => Lanes(chain.Pieces[i]))
                    .OrderByDescending(g => g.Sum(i => chain.NodeS[i + 1] - chain.NodeS[i])).ThenBy(g => g.Key).First().Key;

            // Trims a stretch to ends that face each other (a's start node with b's end node, a's end
            // node with b's start node; start with start, end with end for one direction), each within
            // the collapse distance along a. False when nothing is left.
            private static bool Facing(Chain a, ref int aStart, ref int aEnd, Chain b, ref int bStart, ref int bEnd, double collapse, bool same)
            {
                while (aStart < aEnd && bStart < bEnd)
                {
                    double sa = a.NodeS[aStart], sb = Project(a, b.Node(same ? bStart : bEnd));
                    if (Math.Abs(sa - sb) <= collapse) break;
                    if (sa < sb) aStart++; else if (same) bStart++; else bEnd--;
                }
                while (aStart < aEnd && bStart < bEnd)
                {
                    double sa = a.NodeS[aEnd], sb = Project(a, b.Node(same ? bEnd : bStart));
                    if (Math.Abs(sa - sb) <= collapse) break;
                    if (sa > sb) aEnd--; else if (same) bEnd--; else bStart++;
                }
                return aStart < aEnd && bStart < bEnd;
            }

            // Raised: the two-way type keeping most of each direction's lanes (the merged road runs
            // the first carriageway's way unless the other's lanes fit better that way round), or
            // the one-way type with the lanes summed; capped at the catalogue's widest.
            private (RoadType?, RoadTypeChoice?) RaisedType(Piece a, Piece b, bool same, out bool swap, out bool reverse)
            {
                swap = false; reverse = false;
                bool highway = a.Choice.Best.Highway;
                int la = Lanes(a), lb = Lanes(b);
                if (!a.Choice.Best.OneWay)
                {
                    // A merged two-way deck (a) and a one-way deck beside it (b): b's lanes go to its direction.
                    int forward = la + (same ? lb : 0), backward = (a.Choice.Best.BackwardLanes ?? 1) + (same ? 0 : lb);
                    RoadType[] twoWay = _catalogue.VanillaTypes
                        .Where(t => !t.OneWay && t.Highway == highway && t.BuildsOnGround && !t.UpgradeOnly && t.ForwardLanes.HasValue && t.BackwardLanes.HasValue
                            && (t.BusLanes ?? 0) == 0 && (t.TramLanes ?? 0) == 0).ToArray();
                    RoadType? pick = null;
                    int most = 0;
                    foreach (RoadType t in twoWay.OrderBy(t => t.WidthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal))
                        foreach (bool flip in new[] { false, true })
                        {
                            int f = flip ? t.BackwardLanes!.Value : t.ForwardLanes!.Value, k = flip ? t.ForwardLanes!.Value : t.BackwardLanes!.Value;
                            if (f > forward || k > backward || f + k <= most) continue;
                            most = f + k; pick = t; reverse = flip;
                        }
                    if (pick == null) return (null, null);
                    RoadType p2 = pick;
                    return (p2, new RoadTypeChoice(p2, twoWay.Where(t => t.WidthMeters < p2.WidthMeters).OrderByDescending(t => t.WidthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal)));
                }
                RoadType[] candidates = _catalogue.VanillaTypes
                    .Where(t => t.OneWay == same && t.Highway == highway && t.BuildsOnGround && !t.UpgradeOnly && t.ForwardLanes.HasValue
                        && (same || t.BackwardLanes.HasValue) && (t.BusLanes ?? 0) == 0 && (t.TramLanes ?? 0) == 0)
                    .ToArray();
                RoadType? best = null;
                int bestKept = 0;
                foreach (RoadType t in candidates.OrderBy(t => t.WidthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal))
                    foreach (bool flip in same ? new[] { false } : new[] { false, true })
                    {
                        int forward = flip ? lb : la, backward = flip ? la : lb;
                        int f = t.ForwardLanes!.Value, k = t.BackwardLanes ?? 0;
                        // No direction gets more lanes than mapped (one-way: the sum).
                        if (same ? f > la + lb : f > forward || k > backward || k == 0) continue;
                        int kept = same ? f : f + k;
                        if (kept > bestKept) { bestKept = kept; best = t; swap = flip; }
                    }
                if (best == null) return (null, null);
                RoadType chosen = best;
                return (chosen, new RoadTypeChoice(chosen, candidates.Where(t => t.WidthMeters < chosen.WidthMeters).OrderByDescending(t => t.WidthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal)));
            }

            // The two-way type with the carriageways' lanes per direction, or the nearest narrower.
            // Between types with those lanes, one with a median wins unless it is more than the
            // median allowance wider than the catalogue's first choice.
            private (RoadType?, RoadTypeChoice?) TwoWayType(Piece a, Piece b)
            {
                int wanted = Math.Max(Lanes(a), Lanes(b));
                RoadClass roadClass = (RoadClass)Math.Min((int)a.Facts!.Class, (int)b.Facts!.Class);
                RoadTypeChoice? found = _catalogue.Find(roadClass, RoadDirection.TwoWay, wanted);
                if (found == null) return (null, null);
                RoadType[] all = new[] { found.Best }.Concat(found.NarrowerAlternatives).ToArray();
                RoadType[] fitting = all.Where(t => t.ForwardLanes.HasValue && t.ForwardLanes == t.BackwardLanes && t.ForwardLanes <= wanted).ToArray();
                if (fitting.Length == 0) return (null, null);
                // The catalogue's own first choice for exactly that lane count, or its median twin.
                int lanes = fitting.Max(t => t.ForwardLanes!.Value);
                RoadTypeChoice exact = _catalogue.Find(roadClass, RoadDirection.TwoWay, lanes)!;
                all = new[] { exact.Best }.Concat(exact.NarrowerAlternatives).ToArray();
                RoadType plain = exact.Best;
                RoadType type = HasMedian(plain) ? plain : _catalogue.VanillaTypes
                    .Where(t => !t.OneWay && t.BuildsOnGround && !t.UpgradeOnly && t.Highway == plain.Highway && HasMedian(t)
                        && t.ForwardLanes == lanes && t.BackwardLanes == lanes && RoadTypeFamilies.Of(t) == RoadTypeFamilies.Of(plain)
                        && t.WidthMeters <= plain.WidthMeters + MedianAllowanceMeters)
                    .OrderBy(t => t.WidthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal)
                    .FirstOrDefault() ?? plain;
                return (type, new RoadTypeChoice(type, all.Where(t => t.WidthMeters < type.WidthMeters).Select(MedianTwin).Distinct()));
            }

            // The vanilla two-way type with a median, the same lanes and family and no more width, or the type itself.
            private RoadType MedianTwin(RoadType plain) => HasMedian(plain) || plain.OneWay ? plain : _catalogue.VanillaTypes
                .Where(t => !t.OneWay && t.BuildsOnGround && !t.UpgradeOnly && t.Highway == plain.Highway && HasMedian(t)
                    && t.ForwardLanes == plain.ForwardLanes && t.BackwardLanes == plain.BackwardLanes
                    && RoadTypeFamilies.Of(t) == RoadTypeFamilies.Of(plain) && t.WidthMeters <= plain.WidthMeters)
                .OrderByDescending(t => t.WidthMeters).ThenBy(t => t.PrefabId, StringComparer.Ordinal)
                .FirstOrDefault() ?? plain;

            // A road merged by an earlier raised round carries the lanes of its merged type.
            private static int Lanes(Piece p) => p.Road.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, StringComparison.Ordinal)
                ? p.Choice.Best.ForwardLanes ?? 1
                : p.Facts!.Lanes ?? p.Choice.Best.ForwardLanes ?? 1;

            // A piece is alongside the other carriageway when every sample of it is within the bound
            // of it, running the other way (the same way for a raised pair of one direction). Raised
            // pieces were cut where the bound is crossed (CutWhereTooClose): their ends lie on it, so
            // only the samples between are checked, with half a metre to spare.
            private bool[] PairedPieces(Chain a, Chain b, double bound, bool same = false)
            {
                var paired = new bool[a.Pieces.Count];
                int inner = _raised ? 1 : 0;
                double spare = _raised ? 0.5 : 0;
                for (int i = 0; i < a.Pieces.Count; i++)
                {
                    bool ok = true;
                    for (int k = i * SamplesPerPiece + inner; k <= (i + 1) * SamplesPerPiece - inner && ok; k++)
                    {
                        (double d, int segment) = Nearest(b, a.Points[k]);
                        double dot = Dot(a.DirectionAt(Math.Min(k, a.Points.Count - 2)), b.DirectionAt(segment));
                        // (Raised: ends moved onto an earlier merged deck bend a short piece; 45 degrees there.)
                        double cos = _raised ? RaisedPairCos : Cos;
                        ok = d <= bound + spare && (same ? dot >= cos : dot <= -cos);
                    }
                    paired[i] = ok;
                }
                return paired;
            }

            // Runs of paired pieces; a ramp (a motorway or trunk link) leaving or joining the
            // carriageway of an ordinary road ends one run and starts the next, so the merge stops at
            // the ramp. Motorway carriageways are not split at their ramps: a ramp leaving mid-run
            // keeps them two one-way roads, as their interchanges need.
            private IEnumerable<(int, int)> Stretches(bool[] paired, Chain chain)
            {
                for (int i = 0; i < paired.Length; i++)
                {
                    if (!paired[i]) continue;
                    int j = i;
                    // (Raised: ramps join the merged deck, so they do not end the stretch.)
                    while (j + 1 < paired.Length && paired[j + 1] && (_raised || chain.Pieces[0].Choice.Best.Highway || !HasRamp(chain.Nodes[j + 1], chain))) j++;
                    yield return (i, j);
                    i = j;
                }
            }

            private bool HasRamp(string node, Chain chain) =>
                _nodes[node].Any(p => p.Chain != chain && p.Facts != null && p.Facts.Link && p.Facts.Class <= RoadClass.Trunk);

            /// <summary>
            /// Raised: whether a road on a lower level passes under one deck's stretch and not the
            /// other's. The merged deck there follows the other deck's heights and so does not clear it
            /// (SF's I-80 / US 101 stack: link 26779355 over link 8915588, 8.4 m of 8.5 after merging).
            /// </summary>
            private bool PassesUnderOneOnly(Chain a, int a0, int a1, Chain b, int b0, int b1)
            {
                // Each deck's road pieces at and near the stretch: the decks share a height where they part.
                int level = a.Pieces[0].Facts!.Level;
                RoadPoint[] ends = { a.Node(a0), a.Node(a1), b.Node(b0), b.Node(b1) };
                List<RoadPoint[]> Deck(Chain c)
                {
                    var ids = new HashSet<string>(c.Pieces.Select(x => x.Road.SourceId), StringComparer.Ordinal);
                    return _pieces.Where(x => !x.Removed && ids.Contains(x.Road.SourceId) && (x.Facts?.Level ?? 0) == level
                            && ends.Any(e => Distance(e, x.A) < UnderReachMeters || Distance(e, x.D) < UnderReachMeters))
                        .Select(x => Enumerable.Range(0, SamplesPerPiece + 1).Select(i => Evaluate(x.A, x.B, x.C, x.D, i / (double)SamplesPerPiece)).ToArray()).ToList();
                }
                List<RoadPoint[]> da = Deck(a), db = Deck(b);
                RoadPoint[] la = da.SelectMany(x => x).ToArray(), lb = db.SelectMany(x => x).ToArray();
                var underA = new HashSet<string>(StringComparer.Ordinal);
                var underB = new HashSet<string>(StringComparer.Ordinal);
                double minX = la.Concat(lb).Min(p => p.X), maxX = la.Concat(lb).Max(p => p.X), minZ = la.Concat(lb).Min(p => p.Z), maxZ = la.Concat(lb).Max(p => p.Z);
                foreach (Piece p in _pieces)
                {
                    if (p.Removed || (p.Facts?.Level ?? 0) >= level) continue;
                    if (Math.Max(Math.Max(p.A.X, p.D.X), Math.Max(p.B.X, p.C.X)) < minX || Math.Min(Math.Min(p.A.X, p.D.X), Math.Min(p.B.X, p.C.X)) > maxX
                        || Math.Max(Math.Max(p.A.Z, p.D.Z), Math.Max(p.B.Z, p.C.Z)) < minZ || Math.Min(Math.Min(p.A.Z, p.D.Z), Math.Min(p.B.Z, p.C.Z)) > maxZ) continue;
                    RoadPoint[] line = Enumerable.Range(0, SamplesPerPiece + 1).Select(i => Evaluate(p.A, p.B, p.C, p.D, i / (double)SamplesPerPiece)).ToArray();
                    if (da.Any(d => Crosses(line, d))) underA.Add(p.Road.SourceId);
                    if (db.Any(d => Crosses(line, d))) underB.Add(p.Road.SourceId);
                }
                // By road, not piece: a road split between the decks passes under both.
                return !underA.SetEquals(underB);
            }

            private static bool Crosses(RoadPoint[] p, RoadPoint[] q)
            {
                for (int i = 1; i < p.Length; i++)
                    for (int j = 1; j < q.Length; j++)
                    {
                        double d1 = Side(q[j - 1], q[j], p[i - 1]), d2 = Side(q[j - 1], q[j], p[i]), d3 = Side(p[i - 1], p[i], q[j - 1]), d4 = Side(p[i - 1], p[i], q[j]);
                        if (d1 * d2 < 0 && d3 * d4 < 0) return true;
                    }
                return false;
            }

            private static double Side(RoadPoint a, RoadPoint b, RoadPoint c) => (b.X - a.X) * (c.Z - a.Z) - (b.Z - a.Z) * (c.X - a.X);

            private void Leave(string why)
            {
                Left++;
                LeftBecause[why] = LeftBecause.TryGetValue(why, out int n) ? n + 1 : 1;
            }

            /// <summary>Why recognised pairs were left as two one-way roads, with counts.</summary>
            public SortedDictionary<string, int> LeftBecause { get; } = new SortedDictionary<string, int>(StringComparer.Ordinal);

            // Merges the stretch, or returns why it cannot be merged cleanly.
            private string? TryMerge(Chain a, int aStart, int aEnd, Chain b, int bStart, int bEnd, RoadType type, RoadTypeChoice choice, double bound, double collapse,
                out (int Where, int Left, int Right) split, bool same = false, bool reverse = false)
            {
                split = (0, aStart, aEnd);
                var corridor = new HashSet<Piece>(a.Pieces.Skip(aStart).Take(aEnd - aStart).Concat(b.Pieces.Skip(bStart).Take(bEnd - bStart)));
                // Pieces an earlier merge touched no longer match the chain's geometry.
                if (corridor.Any(p => p.Removed || p.Changed && !_surface)) return "already merged elsewhere";
                if (_raised && same && PassesUnderOneOnly(a, aStart, aEnd, b, bStart, bEnd)) return "a road passes under one deck only";
                var members = new List<string>();
                for (int i = aStart; i <= aEnd; i++) members.Add(a.Nodes[i]);
                for (int j = bStart; j <= bEnd; j++) members.Add(b.Nodes[j]);
                members = members.Distinct(StringComparer.Ordinal).ToList();
                string aFirst = a.Nodes[aStart], aLast = a.Nodes[aEnd], bFirst = b.Nodes[bStart], bLast = b.Nodes[bEnd];
                // b's ends where the merged road starts and ends (b runs the other way unless same).
                string bAtStart = same ? bFirst : bLast, bAtEnd = same ? bLast : bFirst;
                var ends = new HashSet<string>(new[] { aFirst, aLast, bFirst, bLast }, StringComparer.Ordinal);

                // A ramp leaving mid-run, or the map edge, keeps the carriageways apart.
                foreach (string id in members)
                {
                    if (OnBoundary(id)) return "it reaches the map edge";
                    if (!_raised && !ends.Contains(id) && _nodes[id].Any(p => !corridor.Contains(p) && p.Facts != null && p.Facts.Link && p.Facts.Class <= RoadClass.Trunk)) return "a ramp leaves mid-run";
                }

                // A one-way street can fork around a parallel branch. Merging
                // across the inner branch would pull the outer side streets through it.
                if (!_raised && corridor.All(p => p.Facts?.Highway == false))
                {
                    foreach (Piece arm in members.SelectMany(id => _nodes[id]).Distinct())
                    {
                        if (corridor.Contains(arm) || !arm.Eligible || arm.Removed || arm.Road.Name.Length == 0
                            || arm.Road.Name != a.Pieces[aStart].Road.Name || arm.Chain == null) continue;
                        var path = arm.Chain.Points.GetRange(arm.Chain.NodeSamples[arm.ChainIndex],
                            arm.Chain.NodeSamples[arm.ChainIndex + 1] - arm.Chain.NodeSamples[arm.ChainIndex] + 1).ToArray();
                        if (Between(a, aStart, aEnd, b, bStart, bEnd) || Between(b, bStart, bEnd, a, aStart, aEnd))
                            return "another branch of the street runs between them";

                        bool Between(Chain side, int from, int to, Chain other, int first, int last)
                        {
                            var opposite = other.Points.GetRange(other.NodeSamples[first], other.NodeSamples[last] - other.NodeSamples[first] + 1);
                            for (int i = from + 1; i < to; i++)
                            {
                                RoadPoint at = side.Node(i);
                                if (Crosses(path, new[] { at, NearestPoint(opposite, at) })) return true;
                            }
                            return false;
                        }
                    }
                }

                // The centreline: each sample of a, halfway to the nearest point of b's stretch.
                var bPoints = b.Points.GetRange(b.NodeSamples[bStart], b.NodeSamples[bEnd] - b.NodeSamples[bStart] + 1);
                // A class change or deck approach can split a continuous divided street
                // into separate pairing runs. Do not squeeze a single run into the median
                // if both carriageways carry on at both ends and already fit side by side.
                if (!_raised && ends.Count == 4 && corridor.All(p => p.Facts?.Highway == false)
                    && ContinuesBeyond(a.Pieces[aStart], true) && ContinuesBeyond(a.Pieces[aEnd - 1], false)
                    && ContinuesBeyond(b.Pieces[bStart], true) && ContinuesBeyond(b.Pieces[bEnd - 1], false))
                {
                    var aPoints = a.Points.GetRange(a.NodeSamples[aStart], a.NodeSamples[aEnd] - a.NodeSamples[aStart] + 1);
                    double clearance = (a.Pieces.Skip(aStart).Take(aEnd - aStart).Max(p => p.Choice.Best.WidthMeters)
                        + b.Pieces.Skip(bStart).Take(bEnd - bStart).Max(p => p.Choice.Best.WidthMeters)) / 2;
                    if (aPoints.All(p => Distance(p, NearestPoint(bPoints, p)) >= clearance)
                        && bPoints.All(p => Distance(p, NearestPoint(aPoints, p)) >= clearance))
                    {
                        KeepCarriageways.UnionWith(corridor.Select(p => p.Road.SourceId));
                        return "both carriageways continue beyond this stretch and fit side by side";
                    }
                }

                bool ContinuesBeyond(Piece edge, bool start)
                {
                    string id = start ? edge.StartId : edge.EndId;
                    return edge.Road.Name.Length > 0 && _nodes[id].Any(p => !p.Removed && !corridor.Contains(p)
                        && p.Choice.Best.OneWay && p.Facts is { Link: false, Highway: false }
                        && p.Road.Name == edge.Road.Name
                        && (start ? p.EndId == id && Dot(p.EndDirection, edge.StartDirection) >= Cos
                            : p.StartId == id && Dot(edge.EndDirection, p.StartDirection) >= Cos));
                }

                var line = new List<RoadPoint>();
                var linePiece = new List<Piece>();
                // (Raised: the merged deck covers both decks' outer edges, so a wider deck stays nearer.)
                double share = _raised ? b.Pieces.Max(p => p.Choice.Best.WidthMeters) / (a.Pieces.Max(p => p.Choice.Best.WidthMeters) + b.Pieces.Max(p => p.Choice.Best.WidthMeters)) : 0.5;
                RoadPoint Mid(RoadPoint p, RoadPoint q) => new RoadPoint(p.X + (q.X - p.X) * share, p.Z + (q.Z - p.Z) * share);
                line.Add(Mid(a.Node(aStart), b.Node(same ? bStart : bEnd)));
                linePiece.Add(a.Pieces[aStart]);
                for (int k = a.NodeSamples[aStart] + 1; k < a.NodeSamples[aEnd]; k++)
                {
                    RoadPoint p = a.Points[k];
                    line.Add(Mid(p, NearestPoint(bPoints, p)));
                    linePiece.Add(a.Pieces[a.PointPiece[k]]);
                }
                line.Add(Mid(a.Node(aEnd), b.Node(same ? bEnd : bStart)));
                linePiece.Add(a.Pieces[aEnd - 1]);
                var lineS = new List<double> { 0 };
                for (int i = 1; i < line.Count; i++) lineS.Add(lineS[i - 1] + Distance(line[i - 1], line[i]));
                double total = lineS[lineS.Count - 1];
                if (total <= collapse) return "the merged stretch would be too short";

                // Junctions along the merged road: corridor ends, and nodes where other roads meet.
                var first = new Cluster(0) { Position = line[0] };
                var last = new Cluster(total) { Position = line[line.Count - 1] };
                var middle = new List<Cluster>();
                foreach ((string id, double s) in members
                    .Where(id => ends.Contains(id) || _nodes[id].Any(p => !corridor.Contains(p)))
                    .Select(id => (id, ProjectOnLine(line, lineS, Position(id))))
                    .OrderBy(x => x.Item2).ThenBy(x => x.id, StringComparer.Ordinal))
                {
                    Cluster c;
                    if (id == aFirst || id == bAtStart || s < collapse / 2) c = first;
                    else if (id == aLast || id == bAtEnd || s > total - collapse / 2) c = last;
                    else
                    {
                        if (middle.Count == 0 || s - middle[middle.Count - 1].MemberS[0] > collapse) middle.Add(new Cluster(s));
                        c = middle[middle.Count - 1];
                    }
                    c.Members.Add(id); c.MemberS.Add(s);
                }
                foreach (Cluster c in middle)
                {
                    c.S = c.MemberS.Average();
                    c.Position = AtS(line, lineS, c.S);
                }
                var clusters = new[] { first }.Concat(middle.OrderBy(c => c.S)).Concat(new[] { last }).ToList();
                // Separate mapped interchange junctions must stay apart. On a deck, a ramp can
                // meet its own level's carriageways at a split. Keep separate interchange joins
                // when merging the decks would pull an arm across from another level as well.
                int level = a.Pieces[0].Facts!.Level;
                for (int ci = 0; ci < clusters.Count; ci++)
                {
                    Cluster c = clusters[ci];
                    if (c.Members.Count < 2) continue;
                    int foreignNodes = c.Members.Count(m => ForeignArms(m, corridor, a, b).Any());
                    if (foreignNodes < (_raised ? 2 : 1)) continue;
                    if (_raised && !c.Members.SelectMany(m => ForeignArms(m, corridor, a, b)).Any(p => p.Facts!.Level != level)) continue;
                    // A ramp joining one abutment at the deck's own level can share its profile.
                    // A ramp on another level keeps its own junction.
                    if (!_raised && foreignNodes == 1 && PairedAbutments(c, a.Pieces[0].Road.Name,
                        c.Members.SelectMany(m => ForeignArms(m, corridor, a, b)))) continue;
                    if (LinkedGroups(c.Members) < 2) continue;
                    split = SplitAt(ci);
                    return ForeignJoinReason;
                }

                (int Where, int Left, int Right) SplitAt(int ci)
                {
                    if (ci == 0) return (-1, aStart, aEnd);
                    if (ci == clusters.Count - 1) return (1, aStart, aEnd);
                    Cluster c = clusters[ci];
                    double lo = c.MemberS.Min(), hi = c.MemberS.Max();
                    int left = aStart, right = aEnd;
                    for (int i = aStart + 1; i < aEnd; i++)
                    {
                        if (c.Members.Contains(a.Nodes[i])) continue;
                        double s = ProjectOnLine(line, lineS, a.Node(i));
                        if (s < lo) left = i;
                        if (s > hi && right == aEnd) right = i;
                    }
                    return (0, left, right);
                }

                // Check the attached arms and each deck's terminal tangent at the proposed junction.
                // An end whose mapped position already lies on the merged road's surface may move onto its centre line,
                // as a path end inside a wide road's width does; any other end keeps the 10 m sideways limit.
                double sidewaysCap = Math.Max(StreetScores.MaximumEndMove, type.WidthMeters / 2d);
                // On the ground, a junction with a bridge or tunnel end within ramp distance keeps the 10 m limit: merging
                // Borinquen Place in New York near the foot of its two bridges left both too steep to build.
                double GroundCap(Cluster c) => c.Members.Any(id => NearDeckEnd(Position(id))) ? StreetScores.MaximumEndMove : sidewaysCap;
                // Past 10 m, a ground end must lie on the merged road's surface (within half its width of the centre line)
                // and move no more than the 20 m merge limit along it.
                bool OnMergedSurface(Cluster c, RoadPoint origin)
                {
                    double moved = Distance(origin, c.Position);
                    if (moved <= StreetScores.MaximumEndMove + 1e-6) return true;
                    if (GroundCap(c) <= StreetScores.MaximumEndMove) return false;
                    RoadPoint dir = Unit(AtS(line, lineS, c.S - 2), AtS(line, lineS, c.S + 2));
                    double across = Math.Abs(Cross(dir, origin, c.Position));
                    return across <= type.WidthMeters / 2d + 1e-6 && Math.Sqrt(Math.Max(0, moved * moved - across * across)) <= StreetScores.MaximumMergeMove + 1e-6;
                }
                if (_raised)
                    for (int ci = 0; ci < clusters.Count; ci++)
                    {
                        Cluster c = clusters[ci];
                        var endsToFit = c.Members.SelectMany(id => _nodes[id].Where(p => !corridor.Contains(p))
                            .Select(p => (Piece: p, Node: id)));
                        if (c == first)
                            endsToFit = endsToFit.Append((a.Pieces[aStart], aFirst))
                                .Append((b.Pieces[same ? bStart : bEnd - 1], bAtStart));
                        if (c == last)
                            endsToFit = endsToFit.Append((a.Pieces[aEnd - 1], aLast))
                                .Append((b.Pieces[same ? bEnd - 1 : bStart], bAtEnd));
                        var arms = endsToFit.Select(end => (Origin: end.Piece.StartId == end.Node ? end.Piece.A : end.Piece.D,
                            Direction: AwayFrom(end.Piece, end.Node))).Distinct().ToArray();
                        RoadPoint[] joints = c.Members.Select(Position).Distinct().ToArray();
                        bool Fits(RoadPoint target) => joints.All(p => Distance(p, target) <= Math.Min(bound, StreetScores.MaximumMergeMove) + 1e-6)
                            && arms.All(arm => WithinRaisedMove(arm.Origin, arm.Direction, target, sidewaysCap));
                        if (Fits(c.Position)) continue;

                        // Keep the merged deck where a small shift can keep all incoming arms within
                        // the cap. The usual clearance and side checks still have to pass.
                        RoadPoint limited = LimitRaisedMove(c.Position, arms, sidewaysCap);
                        if (Fits(limited))
                        {
                            c.Position = limited;
                            c.MoveLimited = true;
                            continue;
                        }
                        split = SplitAt(ci);
                        return RaisedMoveLimitReason;
                    }
                // The end of a bridge or tunnel piece, or of a motorway or trunk ramp, stays where it is
                // mapped (ticket #78, as for junction merging in RoadsCleanup: moving deck ends onto the
                // merged road bent SF's ramps where they leave the deck); the merged road's junction
                // goes there. Two such ends apart in one junction (both decks of a divided bridge
                // starting where the carriageways merge) still meet in the middle: refusing the merge
                // there left 15 more SF bridge roads out and parted Davis's Mace Boulevard decks.
                // (Raised: every end there is a deck's; they meet on the merged deck instead.)
                foreach (Cluster c in _raised ? new List<Cluster>() : clusters)
                {
                    var abutments = c.Members.Where(id => _nodes[id].Any(p => !corridor.Contains(p)
                        && p.Facts is { Level: > 0, Link: false })).ToArray();
                    // An elevated highway ramp already pins its junction through the interchange rules.
                    if (abutments.Length > 0 && c.Members.Except(abutments).Any(id => !_nodes[id].Any(p =>
                        p.Facts is { Level: > 0, Link: true, Highway: true })))
                        return "one carriageway has a separate mapped bridge abutment";
                    RoadPoint[] kept = c.Members.Where(id => _nodes[id].Any(p => !corridor.Contains(p) && p.Facts != null
                                && (RoadsCleanup.IsInterchange(p.Facts) || _surface && p.Facts.Class <= RoadClass.Trunk)))
                        .Select(Position).ToArray();
                    if (kept.Length > 0 && kept.All(p => Distance(p, kept[0]) <= 0.1)) c.Position = kept[0];
                    else if (_surface && kept.Length > 0) return "it touches separate junctions that must stay in place";
                    if (kept.Length == 0 && (_surface || c.Members.Any(GeneralisedJunction)))
                        c.Position = LimitMove(c.Position, c.Members.SelectMany(Origins).Distinct().ToArray(), _surface ? StreetScores.MaximumEndMove : GroundCap(c));
                }
                // A generalised street junction that would move past the cap at either end of the stretch trims it there and
                // the rest is tried again; one in the middle refuses the stretch.
                if (!_surface && !_raised)
                    for (int ci = 0; ci < clusters.Count; ci++)
                    {
                        Cluster c = clusters[ci];
                        if (c.Members.Any(GeneralisedJunction) && c.Members.Any(id => Origins(id).Any(origin => !OnMergedSurface(c, origin))))
                        {
                            if (ci > 0 && ci < clusters.Count - 1) return JunctionCapLeftReason;
                            split = SplitAt(ci);
                            return JunctionCapReason;
                        }
                    }
                foreach (Cluster c in clusters)
                {
                    foreach (string id in c.Members)
                    {
                        if (Distance(Position(id), c.Position) > StreetScores.MaximumMergeMove) return "it would move a road end more than " + StreetScores.MaximumMergeMove + " m";
                        if (Distance(Position(id), c.Position) > bound
                            || _surface && _sourcePositions[id].Any(origin => Distance(origin, c.Position) > StreetScores.MaximumEndMove + 1e-6))
                            return "the ends do not match";
                    }
                    string firstId = c.Members.OrderBy(m => m, StringComparer.Ordinal).First();
                    c.Id = c.Members.Count == 1 || _surface && firstId.StartsWith("divided:", StringComparison.Ordinal)
                        ? firstId : (_raised ? "raised:" : "divided:") + firstId;
                }

                bool highwayPair = corridor.Any(p => p.Facts?.Highway == true);
                bool affectsHighway = highwayPair;
                foreach (Cluster c in clusters)
                {
                    // An ordinary street keeps its existing junction treatment where a ramp
                    // lands on it. Separate mainline joins remain protected in every merge.
                    string[] highwayEnds = c.Members.Where(id => _nodes[id].Any(p =>
                        p.Facts?.Highway == true && (highwayPair || !p.Facts.Link))).ToArray();
                    if (highwayEnds.Length > 1 || highwayEnds.Length == 1 && Distance(Position(highwayEnds[0]), c.Position) > 0.01)
                        affectsHighway = true;
                }
                HighwayMerge? candidate = null;
                string? exception = null;
                if (affectsHighway)
                {
                    if (_fallback == null) return "it would move or combine separate highway joins";
                    candidate = new HighwayMerge(_raised, corridor.Select(p => p.Road),
                        members.SelectMany(id => _nodes[id]).Where(p => !corridor.Contains(p)).Select(p => p.Road),
                        clusters[0].Position, clusters[clusters.Count - 1].Position);
                    if (!_fallback.TryUse(candidate, out exception)) return "it would move or combine separate highway joins";
                }
                var clusterOf = new Dictionary<string, Cluster>(StringComparer.Ordinal);
                RoadType requestedType = type;
                foreach (Cluster c in clusters) foreach (string m in c.Members) clusterOf[m] = c;
                if (_surface)
                {
                    // A very short spur into a median or turn pocket can point backwards after
                    // centering. Fold its far node into this junction if all its arms fit the cap.
                    var pending = new Queue<string>(clusterOf.Keys);
                    while (pending.Count > 0)
                    {
                        string node = pending.Dequeue();
                        Cluster cluster = clusterOf[node];
                        foreach (Piece arm in _nodes[node].Where(p => !corridor.Contains(p)))
                        {
                            string far = arm.StartId == node ? arm.EndId : arm.StartId;
                            if (clusterOf.ContainsKey(far) || OnBoundary(far) || arm.Facts == null || !SurfaceStreets.IsSurface(arm.Facts)
                                || Distance(arm.A, arm.D) > StreetScores.MaximumEndMove
                                || _nodes[far].Any(p => p.Facts == null || !SurfaceStreets.IsSurface(p.Facts))
                                || !_sourcePositions.TryGetValue(far, out RoadPoint[] origins)
                                || origins.Any(o => Distance(o, cluster.Position) > StreetScores.MaximumEndMove)) continue;
                            RoadPoint direction = AwayFrom(arm, node);
                            RoadPoint end = Position(far);
                            if (Dot(direction, new RoadPoint(end.X - cluster.Position.X, end.Z - cluster.Position.Z)) > 0) continue;
                            cluster.Members.Add(far);
                            clusterOf.Add(far, cluster);
                            pending.Enqueue(far);
                        }
                    }
                }
                RoadType[]? spanTypes = null;
                if (_surface)
                {
                    // Decide against all the junctions of the paired run. A narrower type that
                    // gets through more of them avoids leaving holes or changing type mid-street.
                    double[] spans = clusters.Zip(clusters.Skip(1), (a, b) => Distance(a.Position, b.Position)).ToArray();
                    RoadType[] candidates = new[] { type }.Concat(choice.NarrowerAlternatives).ToArray();
                    bool Fits(double span, RoadType t) => span + 0.1 >= RoadsCleanup.ConnectedMinimumMeters(t);
                    RoadType through = candidates.OrderBy(t => spans.Count(s => !Fits(s, t))).First();
                    // A wider type that fits most of the street's length is kept, and only the stretches too short for it
                    // use a narrower one. (One short stretch between two junctions made a six-lane boulevard a two-lane
                    // street from end to end: Sunset Boulevard in San Francisco, 264 roads there.)
                    double all = spans.Sum();
                    RoadType? wide = candidates.TakeWhile(t => t != through).FirstOrDefault(t => spans.Where(s => Fits(s, t)).Sum() >= MostOfStreet * all);
                    if (wide != null)
                    {
                        RoadType[] narrower = candidates.SkipWhile(t => t != wide).ToArray();
                        spanTypes = spans.Select(s => narrower.FirstOrDefault(t => Fits(s, t)) ?? through).ToArray();
                    }
                    type = wide ?? through;
                    choice = new RoadTypeChoice(type, Array.Empty<RoadType>());
                }

                // A road meeting the merged road must keep its direction. One left shorter than the
                // collapse distance between the merged road and another junction is left to the
                // junction clean-up, which merges junctions that close (RoadsCleanup); a service road
                // (a driveway or parking aisle) left that short is left out instead.
                var shortService = new List<Piece>();
                foreach (Piece other in clusterOf.Keys.SelectMany(m => _nodes[m]).Where(p => !corridor.Contains(p)).Distinct())
                {
                    bool startMoves = clusterOf.TryGetValue(other.StartId, out Cluster? cs), endMoves = clusterOf.TryGetValue(other.EndId, out Cluster? ce);
                    if (startMoves && endMoves) continue; // across the median: left out below
                    RoadPoint from = startMoves ? cs!.Position : other.A, to = endMoves ? ce!.Position : other.D;
                    bool tooShort = Distance(from, to) < collapse && Incident(startMoves ? other.EndId : other.StartId).Count > 2;
                    if (tooShort && other.Facts != null && other.Facts.Class >= RoadClass.Service) { shortService.Add(other); continue; }
                    if (Dot(new RoadPoint(to.X - from.X, to.Z - from.Z), new RoadPoint(other.D.X - other.A.X, other.D.Z - other.A.Z)) <= 0)
                        return "a meeting road would turn back on itself";
                }
                if (!_raised && _restrictedJunctions != null && shortService.Count > 0)
                {
                    var removed = new HashSet<Piece>(corridor.Concat(shortService));
                    foreach (Piece connector in shortService)
                        if (!KeepsRoute(connector, removed, clusterOf, clusters))
                        {
                            KeepCarriageways.UnionWith(corridor.Select(p => p.Road.SourceId));
                            return "a short meeting road has no directed replacement route";
                        }
                }
                // Raised: a road meeting either deck meets the merged one from its own side, not across it.
                if (_raised)
                    foreach (Cluster c in clusters)
                    {
                        RoadPoint dir = Unit(AtS(line, lineS, c.S - 2), AtS(line, lineS, c.S + 2));
                        foreach (string m in c.Members)
                            foreach (Piece other in _nodes[m].Where(p => !corridor.Contains(p)))
                            {
                                RoadPoint end = other.StartId == m ? other.A : other.D, far = Evaluate(other.A, other.B, other.C, other.D, 0.5);
                                double sideEnd = Cross(dir, end, c.Position), sideFar = Cross(dir, far, c.Position);
                                if (Math.Abs(sideEnd) > 1 && Math.Abs(sideFar) > 1 && Math.Sign(sideEnd) != Math.Sign(sideFar)) return "a road meeting it would cross to its other side";
                            }
                    }
                foreach (Piece other in shortService)
                {
                    other.Removed = true;
                    Incident(other.StartId).Remove(other);
                    Incident(other.EndId).Remove(other);
                    Note(other.Road.Feature, ShortServiceReason);
                }

                // Commit: the carriageways go, the merged road comes, other roads meet it.
                bool moveLimited = _raised && clusters.Any(c => c.MoveLimited);
                if (candidate != null) _fallback!.Merges.Add(candidate);
                if (exception != null) HighwayMergeReasons.Add(exception);
                int key = corridor.Min(p => p.Index);
                if (_surface || _sourcePositions.Count > 0)
                    foreach (Cluster c in clusters)
                        _sourcePositions[c.Id] = c.Members.SelectMany(Origins).Distinct().ToArray();
                foreach (Piece p in corridor)
                {
                    p.Removed = true;
                    Incident(p.StartId).Remove(p);
                    Incident(p.EndId).Remove(p);
                    Note(p.Road.Feature, _raised ? RaisedReason(type, total) : MergedReason);
                    if (exception != null) Note(p.Road.Feature, exception);
                    if (moveLimited)
                        Note(p.Road.Feature, "a raised junction was recentered to stay within the road end move limits");
                    if (_surface && type != requestedType)
                        Note(p.Road.Feature, "the street uses " + type.PrefabId + " throughout so its shorter stretches between junctions fit");
                    if (spanTypes != null && spanTypes.Any(t => t != type))
                        Note(p.Road.Feature, "the street's stretches between junctions too short for " + type.PrefabId + " use a narrower type ("
                            + string.Join(", ", spanTypes.Where(t => t != type).Select(t => t.PrefabId).Distinct(StringComparer.Ordinal)) + ")");
                    _builtByMerge.Add(p.Road.Feature);
                }
                foreach (Cluster c in clusters)
                    foreach (string m in c.Members)
                        foreach (Piece other in _nodes[m].ToArray())
                        {
                            bool atStart = other.StartId == m;
                            RoadPoint origin = atStart ? other.A : other.D;
                            double moved = Distance(origin, c.Position);
                            if (moved > 0.1)
                            {
                                string reason = "a piece's end moved " + moved.ToString("0.0", CultureInfo.InvariantCulture);
                                if (_raised)
                                {
                                    (double along, double sideways) = StreetScores.EndMove(origin, AwayFrom(other, m), c.Position);
                                    Note(other.Road.Feature, reason + FormattableString.Invariant($" m onto a merged raised road ({along:0.0} m along, {sideways:0.0} m sideways)")
                                        + (sideways > StreetScores.MaximumEndMove + 0.05 ? FormattableString.Invariant($", over the {StreetScores.MaximumEndMove:0} m sideways limit but within the merged road's surface") : string.Empty));
                                }
                                else
                                {
                                    (double along, double sideways) = StreetScores.EndMove(origin, AwayFrom(other, m), c.Position);
                                    Note(other.Road.Feature, reason + " m onto a merged divided road"
                                        + (!_surface && sideways > StreetScores.MaximumEndMove + 0.05 ? FormattableString.Invariant($" ({sideways:0.0} m sideways, over the {StreetScores.MaximumEndMove:0} m sideways limit but within the merged road's surface)") : string.Empty));
                                }
                                if (exception != null) Note(other.Road.Feature, exception);
                            }
                            if (IsH201Merge(c, candidate) && other.Road.SourceId == "osm:way:210524936")
                            {
                                var move = StreetScores.EndMove(origin, AwayFrom(other, m), c.Position);
                                if (move.Sideways > StreetScores.MaximumEndMove)
                                    Note(other.Road.Feature, FormattableString.Invariant($"documented H201 merge exception: the end moved {move.Sideways:0.0} m sideways, over the {StreetScores.MaximumEndMove:0} m limit, because refusing the merge splits two junctions and overlaps the decks ({move.Sideways:0.000} m sideways, {move.Along:0.000} m along)"));
                            }
                            // Raised: a short piece left beyond the merged deck takes in the rest of its road up to the next junction.
                            if (_raised && moved > 1) TakeInContinuation(other, atStart, corridor);
                            RoadPoint aim = Along(other, atStart, 40);
                            double arm = atStart ? Distance(other.A, other.B) : Distance(other.D, other.C);
                            other.MoveEnd(m, c.Id, c.Position);
                            // Raised: a moved end leaves the merged deck towards the rest of its road.
                            if (_raised && moved > 1)
                            {
                                RoadPoint u = Unit(c.Position, aim);
                                RoadPoint control = new RoadPoint(c.Position.X + u.X * arm, c.Position.Z + u.Z * arm);
                                if (atStart) other.B = control; else other.C = control;
                            }
                            _nodes[m].Remove(other);
                            Incident(c.Id).Add(other);
                        }
                foreach (Cluster c in clusters)
                    foreach (Piece other in Incident(c.Id).ToArray())
                    {
                        // A piece from one junction of the merged road to another (a cross street's
                        // piece across the median) would duplicate the merged road.
                        bool across = other.StartId == other.EndId
                            || (!_surface && clusters.Any(x => x.Id == other.StartId) && clusters.Any(x => x.Id == other.EndId));
                        if (!across) continue;
                        other.Removed = true;
                        Incident(other.StartId).Remove(other);
                        Incident(other.EndId).Remove(other);
                        Note(other.Road.Feature, MedianReason);
                    }

                int sub = 0;
                // A street block merged only in part: the merged road is a road of its own, so the rest of the block keeps one type.
                var partBlocks = new HashSet<string>(_surface || _raised ? Enumerable.Empty<string>() : corridor.Where(p => SurfaceStreets.IsBlock(p.Road))
                    .Select(p => p.Road.PieceId).Distinct().Where(id => _nodes.Values.Any(list => list.Any(q => !q.Removed && q.Road.PieceId == id))), StringComparer.Ordinal);
                string merged = (_raised ? "raised:" + _round.ToString(CultureInfo.InvariantCulture) + "." : _surface ? "street-divided:" : "divided:")
                    + (_nextId++).ToString(CultureInfo.InvariantCulture);
                for (int k = 0; k + 1 < clusters.Count; k++)
                {
                    Cluster from = clusters[k], to = clusters[k + 1];
                    List<RoadPoint> part = SubLine(line, lineS, from.S, to.S, from.Position, to.Position);
                    int mid = NearestIndex(lineS, (from.S + to.S) / 2);
                    RoadSubmission source = linePiece[mid].Road;
                    string name = source.Name.Length != 0 ? source.Name : b.Pieces[bStart].Road.Name;
                    var curves = new List<(RoadPoint, RoadPoint, RoadPoint, RoadPoint)>();
                    Fit(part, 0, curves);
                    // No longer than one game road edge.
                    curves = curves.SelectMany(q => RoadCurveFit.SplitLong(new RoadCurveFit.Cubic(q.Item1, q.Item2, q.Item3, q.Item4)))
                        .Select(q => (q.A, q.B, q.C, q.D)).ToList();
                    for (int c = 0; c < curves.Count; c++)
                    {
                        string startId = c == 0 ? from.Id : merged + ":" + k.ToString(CultureInfo.InvariantCulture) + ":joint:" + c.ToString(CultureInfo.InvariantCulture);
                        string endId = c == curves.Count - 1 ? to.Id : merged + ":" + k.ToString(CultureInfo.InvariantCulture) + ":joint:" + (c + 1).ToString(CultureInfo.InvariantCulture);
                        string pieceId = _raised ? RoadsReport.RaisedPiecePrefix + merged.Substring("raised:".Length) + ":" + source.PieceId
                            : _surface ? SurfaceStreets.BlockPrefix + merged + ":" + k.ToString(CultureInfo.InvariantCulture)
                            : partBlocks.Contains(source.PieceId) ? merged : source.PieceId;
                        // (Raised: drawn against the leading deck where the type's lanes fit that way round.)
                        RoadType spanType = spanTypes?[k] ?? type;
                        var road = reverse
                            ? new RoadSubmission(source.Feature, source.SourceId, pieceId, spanType.PrefabId, endId, startId, curves[c].Item4, curves[c].Item3, curves[c].Item2, curves[c].Item1, name)
                            : new RoadSubmission(source.Feature, source.SourceId, pieceId, spanType.PrefabId, startId, endId, curves[c].Item1, curves[c].Item2, curves[c].Item3, curves[c].Item4, name);
                        var piece = new Piece(-1, road, spanType == type ? choice : new RoadTypeChoice(spanType, Array.Empty<RoadType>()), _surface ? linePiece[mid].Facts : null);
                        _added.Add((key + (sub++) / 100000d, piece));
                        Incident(startId).Add(piece);
                        Incident(endId).Add(piece);
                    }
                }
                return null;

                bool GeneralisedJunction(string id) => _nodes[id].Any(p => SurfaceStreets.IsBlock(p.Road));
                IEnumerable<RoadPoint> Origins(string id) => _sourcePositions.TryGetValue(id, out RoadPoint[] original) ? original : new[] { Position(id) };
            }

            private bool KeepsRoute(Piece connector, HashSet<Piece> removed, Dictionary<string, Cluster> clusterOf, List<Cluster> clusters)
            {
                if (_viaWays?.Contains(connector.Road.SourceId) == true) return false;
                var centreline = new Dictionary<string, List<(string Node, double Length)>>(StringComparer.Ordinal);
                foreach (Cluster c in clusters) centreline.Add(c.Members[0], new List<(string, double)>());
                for (int i = 1; i < clusters.Count; ++i)
                {
                    Cluster a = clusters[i - 1], b = clusters[i];
                    double distance = b.S - a.S;
                    centreline[a.Members[0]].Add((b.Members[0], distance));
                    centreline[b.Members[0]].Add((a.Members[0], distance));
                }
                return Reaches(connector.StartId, connector.EndId)
                    && (connector.Choice.Best.OneWay || Reaches(connector.EndId, connector.StartId));

                bool Reaches(string from, string to)
                {
                    string Representative(string id) => clusterOf.TryGetValue(id, out Cluster? c) ? c.Members[0] : id;
                    string start = Representative(from), target = Representative(to);
                    var distances = new Dictionary<string, double>(StringComparer.Ordinal) { [start] = 0 };
                    var pending = new Queue<(string Node, double Walked)>();
                    pending.Enqueue((start, 0));
                    while (pending.Count > 0)
                    {
                        var (node, walked) = pending.Dequeue();
                        if (node == target) return true;
                        IEnumerable<string> members = clusterOf.TryGetValue(node, out Cluster? cluster) ? cluster.Members : new[] { node };
                        if (members.Any(m => _restrictedJunctions?.Contains(m) == true)) continue;
                        if (centreline.TryGetValue(node, out var spans))
                            foreach (var span in spans) Enqueue(span.Node, walked + span.Length);
                        foreach (string member in members)
                        foreach (Piece other in Incident(member))
                        {
                            if (removed.Contains(other) || _viaWays?.Contains(other.Road.SourceId) == true) continue;
                            bool forward = other.StartId == member;
                            if (!forward && other.Choice.Best.OneWay) continue;
                            Enqueue(Representative(forward ? other.EndId : other.StartId), walked + Length(other));
                        }
                    }
                    return false;

                    void Enqueue(string node, double distance)
                    {
                        if (distance > ReplacementRouteMeters || (distances.TryGetValue(node, out double known) && known <= distance)) return;
                        distances[node] = distance;
                        pending.Enqueue((node, distance));
                    }
                }
            }

            // When a junction was already joined to the other street's centreline, choose a
            // position that still fits all mapped arms of both streets.
            private bool IsH201Merge(Cluster cluster, HighwayMerge? candidate)
                => !_raised && !_surface && candidate != null
                    && cluster.Id == "divided:osm:way:1576012471:part:000000:joint:2"
                    && candidate.Sources.SetEquals(new[] { "osm:way:210524936", "osm:way:1576012471", "osm:way:217889656" });

            private static RoadPoint LimitMove(RoadPoint target, RoadPoint[] origins, double cap)
            {
                RoadPoint point = target;
                for (int pass = 0; pass < 32; pass++)
                {
                    if (origins.All(o => Distance(o, point) <= cap + 1e-6)) break;
                    foreach (RoadPoint origin in origins)
                    {
                        double distance = Distance(origin, point);
                        if (distance <= cap) continue;
                        double t = cap / distance;
                        point = new RoadPoint(origin.X + (point.X - origin.X) * t, origin.Z + (point.Z - origin.Z) * t);
                    }
                }
                return point;
            }

            private IEnumerable<Piece> ForeignArms(string node, HashSet<Piece> corridor, Chain a, Chain b) =>
                _nodes[node].Where(p => !corridor.Contains(p) && p.Chain != a && p.Chain != b && p.Facts != null
                    && ((p.Facts.Link && p.Facts.Class <= RoadClass.Trunk && (_raised || !p.Facts.Grade || _nodes[node].Count > 2))
                        || (p.Choice.Best.Highway && p.Facts.Grade && _nodes[node].Count > 2 && !ContinuesCarriageway(p, node))));

            private bool PairedAbutments(Cluster cluster, string name, IEnumerable<Piece> arms)
            {
                if (cluster.Members.Count != 2 || name.Length == 0) return false;
                int[] levels = arms.Select(p => p.Facts!.Level).Distinct().ToArray();
                return levels.Length == 1 && cluster.Members.All(m => _nodes[m].Any(p =>
                    p.Facts is { Grade: true, Link: false } && p.Road.Name == name && p.Facts.Level == levels[0]));
            }

            // Ends of bridge and tunnel pieces in a grid, for NearDeckEnd.
            private Dictionary<(long, long), List<RoadPoint>>? _deckEnds;

            // Whether a bridge or tunnel piece ends within DeckRampMeters of the point.
            private bool NearDeckEnd(RoadPoint point)
            {
                if (_deckEnds == null)
                {
                    _deckEnds = new Dictionary<(long, long), List<RoadPoint>>();
                    foreach (Piece p in _nodes.Values.SelectMany(list => list).Distinct().Where(p => p.Facts is { Level: not 0 }))
                        foreach (RoadPoint end in new[] { p.A, p.D })
                        {
                            var key = (Cell(end.X, DeckRampMeters), Cell(end.Z, DeckRampMeters));
                            if (!_deckEnds.TryGetValue(key, out List<RoadPoint>? list)) _deckEnds.Add(key, list = new List<RoadPoint>());
                            list.Add(end);
                        }
                }
                long cx = Cell(point.X, DeckRampMeters), cz = Cell(point.Z, DeckRampMeters);
                for (long dx = -1; dx <= 1; dx++)
                    for (long dz = -1; dz <= 1; dz++)
                        if (_deckEnds.TryGetValue((cx + dx, cz + dz), out List<RoadPoint>? ends) && ends.Any(end => Distance(end, point) <= DeckRampMeters))
                            return true;
                return false;
            }

            // A portal or abutment can interrupt a chain through a change of level or direction.
            private bool ContinuesCarriageway(Piece arm, string node) => _nodes[node].Any(p => p.Chain != null && p != arm
                && p.Road.Name.Length > 0 && p.Road.Name == arm.Road.Name && p.Facts!.Class == arm.Facts!.Class
                && Dot(AwayFrom(arm, node), AwayFrom(p, node)) <= -Cos);

            private static RoadPoint LimitRaisedMove(RoadPoint target, (RoadPoint Origin, RoadPoint Direction)[] arms, double sidewaysCap)
            {
                RoadPoint point = target;
                for (int pass = 0; pass < 16; pass++)
                {
                    RoadPoint before = point;
                    foreach ((RoadPoint origin, RoadPoint direction) in arms)
                    {
                        double sideways = Cross(direction, point, origin);
                        double excess = Math.Abs(sideways) - sidewaysCap;
                        if (excess > 1e-6)
                        {
                            double offset = Math.Sign(sideways) * excess;
                            point = new RoadPoint(point.X + direction.Z * offset, point.Z - direction.X * offset);
                        }
                        double distance = Distance(origin, point);
                        if (distance > StreetScores.MaximumMergeMove)
                        {
                            double t = (StreetScores.MaximumMergeMove - 1e-6) / distance;
                            point = new RoadPoint(origin.X + (point.X - origin.X) * t, origin.Z + (point.Z - origin.Z) * t);
                        }
                    }
                    if (Distance(before, point) <= 1e-6) break;
                }
                return point;
            }

            private static bool WithinRaisedMove(RoadPoint origin, RoadPoint direction, RoadPoint target, double sidewaysCap)
            {
                if (Distance(origin, target) > StreetScores.MaximumMergeMove + 1e-6) return false;
                (double along, double sideways) = StreetScores.EndMove(origin, direction, target);
                return along <= StreetScores.MaximumMergeMove + 1e-6 && sideways <= sidewaysCap + 1e-6;
            }

            private static RoadPoint AwayFrom(Piece p, string node) => p.StartId == node ? p.StartDirection : Unit(p.D, p.C, p.B, p.A);

            // How many groups the members fall into, members linked when the roads as they are join
            // them within the recognition distance (a cross-link across the median, one cross street).
            private int LinkedGroups(List<string> members)
            {
                var group = members.ToDictionary(m => m, m => m, StringComparer.Ordinal);
                string Find(string m) { while (group[m] != m) m = group[m]; return m; }
                foreach (string m in members)
                {
                    var best = new Dictionary<string, double>(StringComparer.Ordinal) { [m] = 0 };
                    var queue = new SortedSet<(double D, string Id)>(Comparer<(double, string)>.Create((x, y) => { int c = x.Item1.CompareTo(y.Item1); return c != 0 ? c : string.CompareOrdinal(x.Item2, y.Item2); })) { (0, m) };
                    while (queue.Count > 0)
                    {
                        var top = queue.Min;
                        queue.Remove(top);
                        if (top.Id != m && group.ContainsKey(top.Id)) group[Find(top.Id)] = Find(m);
                        foreach (Piece p in Incident(top.Id))
                        {
                            string to = p.StartId == top.Id ? p.EndId : p.StartId;
                            double d = top.D + Length(p);
                            if (d > RecognitionMeters || (best.TryGetValue(to, out double known) && known <= d)) continue;
                            if (best.ContainsKey(to)) queue.Remove((known, to));
                            best[to] = d;
                            queue.Add((d, to));
                        }
                    }
                }
                return members.Select(Find).Distinct(StringComparer.Ordinal).Count();
            }

            /// <summary>
            /// Raised: cuts the pieces of every pair of decks too close to build both where the
            /// stretch of being too close begins and ends (at a node instead when one is within
            /// <see cref="RaisedSnapMeters"/>), on both decks opposite each other, so the merge can end
            /// exactly there. Returns the pieces with the cuts.
            /// </summary>
            public List<(RoadSubmission Road, RoadTypeChoice Choice)> CutWhereTooClose(HashSet<string> cutIds)
            {
                BuildChains();
                var cuts = new Dictionary<Chain, List<double>>();
                foreach ((Chain a, Chain b, bool same) in CandidatePairs())
                    foreach ((double s0, double s1) in CloseRuns(a, b, same))
                    {
                        CutOpposite(a, b, s0, cuts);
                        CutOpposite(a, b, s1, cuts);
                    }
                var parts = new Dictionary<Piece, List<double>>();
                foreach (KeyValuePair<Chain, List<double>> c in cuts)
                {
                    double previous = double.NegativeInfinity;
                    foreach (double s in c.Value.OrderBy(x => x))
                    {
                        if (s - previous < 2) continue;
                        previous = s;
                        (Piece piece, double t) = PieceAt(c.Key, s);
                        if (t < 0.02 || t > 0.98) continue;
                        if (!parts.TryGetValue(piece, out List<double>? list)) parts.Add(piece, list = new List<double>());
                        list.Add(t);
                    }
                }
                var output = new List<(RoadSubmission, RoadTypeChoice)>();
                int nextCut = 0;
                foreach (Piece p in _pieces)
                {
                    if (!parts.TryGetValue(p, out List<double>? ts)) { output.Add((p.Road, p.Choice)); continue; }
                    RoadSubmission r = p.Road;
                    RoadPoint a = r.Start, b = r.Control1, c = r.Control2, d = r.End;
                    string from = r.StartEndpoint;
                    double done = 0;
                    foreach (double t in ts.OrderBy(x => x))
                    {
                        double local = (t - done) / (1 - done);
                        (RoadPoint[] head, RoadPoint[] tail) = SplitCubic(a, b, c, d, local);
                        // A later round can cut another part with the same source piece ID.
                        string id = "raised-cut:" + (nextCut++).ToString(CultureInfo.InvariantCulture) + ":" + r.PieceId;
                        while (!cutIds.Add(id)) id += ":later-cut";
                        output.Add((new RoadSubmission(r.Feature, r.SourceId, r.PieceId, r.PrefabId, from, id, head[0], head[1], head[2], head[3], r.Name, r.PredictedRefusal), p.Choice));
                        a = tail[0]; b = tail[1]; c = tail[2]; d = tail[3];
                        from = id;
                        done = t;
                    }
                    output.Add((new RoadSubmission(r.Feature, r.SourceId, r.PieceId, r.PrefabId, from, r.EndEndpoint, a, b, c, d, r.Name, r.PredictedRefusal), p.Choice));
                }
                return output;
            }

            // Stretches of a where it is too close to b (within the raised bound, running b's way when
            // same, against it otherwise) for at least the minimum length, from where to where along a.
            private IEnumerable<(double, double)> CloseRuns(Chain a, Chain b, bool same)
            {
                int n = a.Points.Count;
                var excess = new double[n];
                var close = new bool[n];
                for (int k = 0; k < n; k++)
                {
                    (double d, int segment) = Nearest(b, a.Points[k]);
                    double bound = RaisedBound(a.Pieces[a.PointPiece[k]], b.Pieces[b.PointPiece[segment + 1]]);
                    double dot = Dot(a.DirectionAt(Math.Min(k, n - 2)), b.DirectionAt(segment));
                    excess[k] = d - bound;
                    close[k] = excess[k] <= 0 && (same ? dot >= Cos : dot <= -Cos);
                }
                for (int k = 0; k < n; k++)
                {
                    if (!close[k]) continue;
                    int j = k;
                    while (j + 1 < n && close[j + 1]) j++;
                    double s0 = Edge(a, excess, k - 1, k), s1 = Edge(a, excess, j + 1, j);
                    if (s1 - s0 >= RaisedMinimumMeters) yield return (s0, s1);
                    k = j;
                }
            }

            // Where the bound is crossed between the sample outside and the sample inside (the inside
            // one at the chain's ends, or where only the direction parts them).
            private static double Edge(Chain a, double[] excess, int outside, int inside)
            {
                if (outside < 0 || outside >= excess.Length || excess[outside] <= 0) return a.S[inside];
                double f = excess[outside] / (excess[outside] - excess[inside]);
                return a.S[outside] + (a.S[inside] - a.S[outside]) * f;
            }

            // A cut on a at s and on b opposite it; at a node instead where one is near (b's node
            // re-projected onto a, so the two cuts face each other).
            private static void CutOpposite(Chain a, Chain b, double s, Dictionary<Chain, List<double>> cuts)
            {
                s = Snap(a, s, out bool aNode);
                RoadPoint p = AtS(a.Points, a.S, s);
                double sb = Snap(b, Project(b, p), out bool bNode);
                if (bNode) s = Snap(a, Project(a, AtS(b.Points, b.S, sb)), out aNode);
                if (!aNode) Add(cuts, a, s);
                if (!bNode) Add(cuts, b, sb);
            }

            private static void Add(Dictionary<Chain, List<double>> cuts, Chain c, double s)
            {
                if (!cuts.TryGetValue(c, out List<double>? list)) cuts.Add(c, list = new List<double>());
                list.Add(s);
            }

            private static double Snap(Chain c, double s, out bool node)
            {
                int best = 0;
                for (int i = 1; i < c.NodeS.Count; i++) if (Math.Abs(c.NodeS[i] - s) < Math.Abs(c.NodeS[best] - s)) best = i;
                node = Math.Abs(c.NodeS[best] - s) <= RaisedSnapMeters;
                return node ? c.NodeS[best] : s;
            }

            // The piece of the chain at s along it, and the curve parameter there.
            private static (Piece, double) PieceAt(Chain c, double s)
            {
                for (int k = 0; k + 1 < c.Points.Count; k++)
                {
                    if (s > c.S[k + 1] && k + 2 < c.Points.Count) continue;
                    int piece = c.PointPiece[k + 1];
                    double span = c.S[k + 1] - c.S[k], f = span <= 0 ? 0 : Math.Max(0, Math.Min(1, (s - c.S[k]) / span));
                    return (c.Pieces[piece], (k - piece * SamplesPerPiece + f) / SamplesPerPiece);
                }
                return (c.Pieces[c.Pieces.Count - 1], 1);
            }

            // Raised: a piece whose end moved onto the merged deck, shorter than 40 m, is joined with
            // the next piece of its road through a joint (a node only the two meet), so it has room to
            // turn from the merged deck back onto its own line.
            private void TakeInContinuation(Piece p, bool movedAtStart, HashSet<Piece> corridor)
            {
                while (Length(p) < 40)
                {
                    string far = movedAtStart ? p.EndId : p.StartId;
                    Piece[] onward = Incident(far).Where(q => q != p).ToArray();
                    if (onward.Length != 1) return;
                    Piece q = onward[0];
                    if (q.Removed || corridor.Contains(q) || q.Road.SourceId != p.Road.SourceId || q.Road.PrefabId != p.Road.PrefabId
                        || (movedAtStart ? q.StartId != far : q.EndId != far) || q.StartId == q.EndId) return;
                    if (movedAtStart) { p.C = q.C; p.D = q.D; p.EndId = q.EndId; }
                    else { p.A = q.A; p.B = q.B; p.StartId = q.StartId; }
                    string kept = movedAtStart ? q.EndId : q.StartId;
                    q.Removed = true;
                    Incident(far).Remove(q); Incident(far).Remove(p);
                    Incident(kept).Remove(q); Incident(kept).Add(p);
                    p.Changed = true;
                }
            }

            private static double Length(Piece p)
            {
                double length = 0;
                RoadPoint previous = p.A;
                for (int i = 1; i <= 16; i++) { RoadPoint q = Evaluate(p.A, p.B, p.C, p.D, i / 16d); length += Distance(previous, q); previous = q; }
                return length;
            }

            private RoadPoint Position(string id)
            {
                Piece p = _nodes[id].First();
                return p.StartId == id ? p.A : p.D;
            }

            private void Note(string feature, string reason)
            {
                if (!_notes.TryGetValue(feature, out List<string>? list)) _notes.Add(feature, list = new List<string>());
                if (!list.Contains(reason)) list.Add(reason);
            }

            public void UpdateReport(List<ReportEntry> report)
            {
                if (_notes.Count == 0) return;
                var remaining = new HashSet<string>(Output().Select(p => p.Road.Feature), StringComparer.Ordinal);
                for (int i = 0; i < report.Count; i++)
                {
                    ReportEntry entry = report[i];
                    if (!_notes.TryGetValue(entry.Feature, out List<string>? notes) || entry.Outcome == Outcome.Skipped) continue;
                    string reason = string.Join("; ", notes);
                    if (!remaining.Contains(entry.Feature) && !_builtByMerge.Contains(entry.Feature))
                        report[i] = new ReportEntry(Outcome.Skipped, entry.Feature, reason, entry.Count);
                    else
                    {
                        Outcome outcome = notes.All(note => note.StartsWith(RaisedRefusalPrefix, StringComparison.Ordinal))
                            ? entry.Outcome : Outcome.Approximated;
                        report[i] = new ReportEntry(outcome, entry.Feature, entry.Reason.Length == 0 ? reason : entry.Reason + "; " + reason, entry.Count);
                    }
                }
            }

            public List<(RoadSubmission Road, RoadTypeChoice Choice)> Output() =>
                _pieces.Where(p => !p.Removed).Select(p => ((double)p.Index, p))
                    .Concat(_added.Where(x => !x.Piece.Removed))
                    .OrderBy(x => x.Item1)
                    .Select(x => (Submission(x.Item2), x.Item2.Choice))
                    .ToList();

            private static RoadSubmission Submission(Piece p)
            {
                if (!p.Changed) return p.Road;
                RoadSubmission r = p.Road;
                return new RoadSubmission(r.Feature, r.SourceId, r.PieceId, r.PrefabId, p.StartId, p.EndId, p.A, p.B, p.C, p.D, r.Name, r.PredictedRefusal);
            }
        }

        // Splits the polyline until one cubic follows it within the tolerance.
        private static void Fit(List<RoadPoint> points, int depth, List<(RoadPoint, RoadPoint, RoadPoint, RoadPoint)> curves)
        {
            RoadPoint a = points[0], d = points[points.Count - 1];
            var s = new List<double> { 0 };
            for (int i = 1; i < points.Count; i++) s.Add(s[i - 1] + Distance(points[i - 1], points[i]));
            double length = s[s.Count - 1], reach = Math.Min(length / 3d, 20d);
            RoadPoint startDir = Unit(a, AtS(points, s, reach)), endDir = Unit(d, AtS(points, s, length - reach));
            RoadPoint b = new RoadPoint(a.X + startDir.X * length / 3d, a.Z + startDir.Z * length / 3d);
            RoadPoint c = new RoadPoint(d.X + endDir.X * length / 3d, d.Z + endDir.Z * length / 3d);
            if (points.Count <= 2 || depth >= 6) { curves.Add((a, b, c, d)); return; }
            var curve = new List<RoadPoint>();
            for (int i = 0; i <= 32; i++) curve.Add(Evaluate(a, b, c, d, i / 32d));
            if (points.All(p => Distance(p, NearestPoint(curve, p)) <= FitToleranceMeters)) { curves.Add((a, b, c, d)); return; }
            int split = Math.Max(1, Math.Min(points.Count - 2, NearestIndex(s, length / 2)));
            Fit(points.Take(split + 1).ToList(), depth + 1, curves);
            Fit(points.Skip(split).ToList(), depth + 1, curves);
        }

        private static List<RoadPoint> SubLine(List<RoadPoint> line, List<double> s, double from, double to, RoadPoint start, RoadPoint end)
        {
            var part = new List<RoadPoint> { start };
            for (int i = 0; i < line.Count; i++)
                if (s[i] > from + 0.01 && s[i] < to - 0.01) part.Add(line[i]);
            part.Add(end);
            return part;
        }

        private static RoadPoint AtS(List<RoadPoint> line, List<double> s, double at)
        {
            if (at <= 0) return line[0];
            for (int i = 1; i < line.Count; i++)
                if (s[i] >= at)
                {
                    double span = s[i] - s[i - 1], t = span <= 0 ? 0 : (at - s[i - 1]) / span;
                    return new RoadPoint(line[i - 1].X + (line[i].X - line[i - 1].X) * t, line[i - 1].Z + (line[i].Z - line[i - 1].Z) * t);
                }
            return line[line.Count - 1];
        }

        private static double ProjectOnLine(List<RoadPoint> line, List<double> s, RoadPoint p)
        {
            double best = double.MaxValue, at = 0;
            for (int i = 1; i < line.Count; i++)
            {
                (double d, double t) = SegmentDistance(p, line[i - 1], line[i]);
                if (d < best) { best = d; at = s[i - 1] + (s[i] - s[i - 1]) * t; }
            }
            return at;
        }

        private static double Project(Chain chain, RoadPoint p) => ProjectOnLine(chain.Points, chain.S, p);

        private static (double Distance, int Segment) Nearest(Chain chain, RoadPoint p)
        {
            double best = double.MaxValue; int segment = 0;
            for (int i = 1; i < chain.Points.Count; i++)
            {
                double d = DistanceToSegment(p, chain.Points[i - 1], chain.Points[i]);
                if (d < best) { best = d; segment = i - 1; }
            }
            return (best, segment);
        }

        private static RoadPoint NearestPoint(List<RoadPoint> line, RoadPoint p)
        {
            double best = double.MaxValue; RoadPoint at = line[0];
            for (int i = 1; i < line.Count; i++)
            {
                (double d, double t) = SegmentDistance(p, line[i - 1], line[i]);
                if (d < best) { best = d; at = new RoadPoint(line[i - 1].X + (line[i].X - line[i - 1].X) * t, line[i - 1].Z + (line[i].Z - line[i - 1].Z) * t); }
            }
            return at;
        }

        private static int NearestIndex(List<double> s, double at)
        {
            int best = 0;
            for (int i = 1; i < s.Count; i++) if (Math.Abs(s[i] - at) < Math.Abs(s[best] - at)) best = i;
            return best;
        }

        private static (double Distance, double T) SegmentDistance(RoadPoint p, RoadPoint a, RoadPoint b)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
            double t = l2 <= 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Z - a.Z) * dz) / l2));
            return (Distance(p, new RoadPoint(a.X + dx * t, a.Z + dz * t)), t);
        }

        private static double DistanceToSegment(RoadPoint p, RoadPoint a, RoadPoint b) => SegmentDistance(p, a, b).Distance;

        private static bool OnBoundary(string id) => id.IndexOf(":boundary:", StringComparison.Ordinal) >= 0;

        // The game marks no median bit; "Divided" in the stable prefab identity is the evidence.
        private static bool HasMedian(RoadType t) => t.PrefabId.IndexOf("Divided", StringComparison.OrdinalIgnoreCase) >= 0;

        private static long Cell(double v, double size) => (long)Math.Floor(v / size);

        private static RoadPoint Mid(RoadPoint a, RoadPoint b) => new RoadPoint((a.X + b.X) / 2d, (a.Z + b.Z) / 2d);

        private static double Dot(RoadPoint a, RoadPoint b) => a.X * b.X + a.Z * b.Z;

        private static double Distance(RoadPoint a, RoadPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

        private static RoadPoint Unit(RoadPoint from, RoadPoint to)
        {
            double d = Distance(from, to);
            return d <= 1e-9 ? new RoadPoint(0, 0) : new RoadPoint((to.X - from.X) / d, (to.Z - from.Z) / d);
        }

        // Direction leaving origin towards the first distinct control point; sign -1 reverses it.
        private static RoadPoint Unit(RoadPoint origin, RoadPoint p1, RoadPoint p2, RoadPoint p3, int sign = 1)
        {
            foreach (RoadPoint p in new[] { p1, p2, p3 })
            {
                RoadPoint u = Unit(origin, p);
                if (u.X != 0 || u.Z != 0) return new RoadPoint(sign * u.X, sign * u.Z);
            }
            return new RoadPoint(0, 0);
        }

        // The report reason of a raised road merged with the deck beside it (RoadsReport.RaisedMergedMarker).
        private static string RaisedReason(RoadType type, double length) =>
            "pieces of it merged with the " + RoadsReport.RaisedMergedMarker + " into one " + (type.OneWay ? "one-way" : "two-way") + " raised road ("
            + type.PrefabId.Substring(type.PrefabId.IndexOf(':') + 1) + ") over " + length.ToString("0", CultureInfo.InvariantCulture)
            + " m: the two decks would overlap or stand closer than " + RaisedGapMeters.ToString("0", CultureInfo.InvariantCulture) + " m apart, which the game refuses";

        // A two-way deck merged by an earlier raised round.
        private static bool MergedRaised(Piece p) => !p.Choice.Best.OneWay && p.Road.PieceId.StartsWith(RoadsReport.RaisedPiecePrefix, StringComparison.Ordinal);

        // The point of the piece this far along it from one end (at most half way).
        private static RoadPoint Along(Piece p, bool fromStart, double metres)
        {
            var points = new List<RoadPoint>();
            for (int i = 0; i <= 16; i++) points.Add(Evaluate(p.A, p.B, p.C, p.D, fromStart ? i / 16d : 1 - i / 16d));
            var s = new List<double> { 0 };
            for (int i = 1; i < points.Count; i++) s.Add(s[i - 1] + Distance(points[i - 1], points[i]));
            return AtS(points, s, Math.Min(metres, s[s.Count - 1] / 2));
        }

        // Which side of the line through origin along dir p lies on (positive to the left), in metres.
        private static double Cross(RoadPoint dir, RoadPoint p, RoadPoint origin) => dir.X * (p.Z - origin.Z) - dir.Z * (p.X - origin.X);

        // De Casteljau at t: the two halves' control points.
        private static (RoadPoint[], RoadPoint[]) SplitCubic(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d, double t)
        {
            RoadPoint Lerp(RoadPoint p, RoadPoint q) => new RoadPoint(p.X + (q.X - p.X) * t, p.Z + (q.Z - p.Z) * t);
            RoadPoint ab = Lerp(a, b), bc = Lerp(b, c), cd = Lerp(c, d), abc = Lerp(ab, bc), bcd = Lerp(bc, cd), m = Lerp(abc, bcd);
            return (new[] { a, ab, abc, m }, new[] { m, bcd, cd, d });
        }

        private static RoadPoint Evaluate(RoadPoint a, RoadPoint b, RoadPoint c, RoadPoint d, double t)
        {
            double u = 1 - t, w0 = u * u * u, w1 = 3 * u * u * t, w2 = 3 * u * t * t, w3 = t * t * t;
            return new RoadPoint(w0 * a.X + w1 * b.X + w2 * c.X + w3 * d.X, w0 * a.Z + w1 * b.Z + w2 * c.Z + w3 * d.Z);
        }
    }
}
