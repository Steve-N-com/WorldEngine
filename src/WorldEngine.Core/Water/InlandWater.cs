using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorldEngine.Core.Geodesy;
using WorldEngine.Core.Geometry;
using WorldEngine.Core.Import;
using WorldEngine.Core.Terrain;

namespace WorldEngine.Core.Water
{
    /// <summary>
    /// Plans lakes, rivers, canals and streams on the sampled real heights (before the vertical
    /// fit) and carves them, together with the sea, into the terrain. Approach and constants after
    /// Real World Maps: Overlay &amp; Builder (MapOverlay/Lakes.cs and Rivers.cs, MIT):
    /// <list type="bullet">
    /// <item>Lakes: connected lake cells, surface at the median of the ground under them (the
    /// elevation data is roughly flat over water), a bed that deepens from the shore, a low bank
    /// around them, and water sources from the deepest point outwards until the lake is covered.
    /// Ponds under 1.5 ha are skipped.</item>
    /// <item>Rivers and canals: tile pieces stitched into runs, the path smoothed, the whole
    /// network levelled from its outlets (sea, lakes, or its lowest point) so water only ever
    /// runs downhill, a channel at least 20 m wide carved to the mapped water area, banks, and
    /// sources every 1200 m along the run.</item>
    /// <item>Creeks (named streams at least 1 km long, or streams joining two water areas): planned
    /// like rivers along their valley floor, with sources every 600 m (ticket #77).</item>
    /// <item>Other streams: carved as shallow dry channels; CS2 water cannot hold anything that small.</item>
    /// </list>
    /// Everything is in CS2 metres horizontally (x east, z north, origin at the map centre) and
    /// real metres vertically.
    /// </summary>
    internal static class InlandWater
    {
        // Lakes.
        public const double MinimumLakeAreaSquareMetres = 15000d;   // 1.5 ha
        private const float LakeShoreDepth = 1.5f, LakeMaximumDepth = 10f, LakeSlope = 0.12f;
        private const int BankCells = 3;
        private const float BankHeight = 0.6f;
        private const float MaximumSurfaceSpread = 15f;  // OSM says it is a lake, so only clear nonsense is dropped
        private const float SeaLevelLake = 1f;           // lakes this low on a coast are part of the sea
        private const float MinimumSourceRadius = 12f, MaximumSourceRadius = 2400f; // the editor allows 2500
        private const float SourceCoverage = 0.9f, MinimumExtraRadius = 30f;
        private const int MaximumSourcesPerLake = 60, MaximumLakeSources = 400;

        // Rivers and canals.
        private const double Step = 12d;                 // metres between samples along a run
        private const float DefaultRiverWidth = 25f, DefaultCanalWidth = 12f; // real metres, when no water area is mapped
        public const float MinimumChannelWidth = 20f;    // game metres: thinner channels do not hold water well
        private const float MaximumChannelWidth = 600f, MinimumFlat = 4f;
        private const double ChannelAreaHalfWidth = 60d; // lake areas no wider than 120 m that a canal runs along are its water
        private const float MinimumDepth = 3f, MaximumDepth = 8f, DepthBase = 2.5f, DepthPerWidth = 0.05f;
        private const float BelowGround = 1.5f;          // water surface below the ground profile
        private const double NodeSize = 24d;             // river points this close share a height
        private const float MinimumFall = 0.004f;        // per node: water never stands still
        private const float Freeboard = 0.8f, CutSlope = 0.35f, MaximumCut = 150f, FillSlope = 0.12f, FillReach = 80f;
        private const int PathPasses = 2, PathWindow = 6, ProfileSmooth = 20, WidthWindow = 12;
        // Samples either side for the ground median under a channel. The median of a window over a
        // steadily falling river is its centre, so real slopes stay; pits in the elevation data
        // shorter than the window (about 1 km) do not drag the network down.
        private const int ProfileWindow = 40;
        public const double SourceSpacing = 1200d;
        private const float NoSourceBelow = 0.5f;        // a surface this low is the sea's
        private const float MinimumRiverSourceRadius = 10f;
        private const int MaximumRiverSources = 400;
        public const double MinimumNetworkLength = 400d;
        private const double Snap = 6d;                  // tile pieces that end this close are one line
        private const double OpenTunnelShare = 0.8;      // a "tunnel" this much over mapped open water is open

        // Creeks: streams planned like rivers (ticket #77). CS2 water lives on 7 m cells
        // (Game.Simulation.WaterSystem.kCellSize = 7, a 2048 x 2048 texture over the 14336 m map),
        // so a channel must span a few cells with its centre cells well below its banks; the
        // river channel at its default 25 m (3.75 m deep, about 3.5 cells) holds water in the game
        // (Putah Creek in Davis; the Merced and Illilouette Creek in Yosemite, 79-97% of the check
        // points). Narrower streams would need a channel the game cannot resolve, so they stay dry.
        public const double MinimumCreekLength = 1000d;  // named streams this long inside the map get water
        /// <summary>A river or canal network whose water can leave nowhere stays dry, as a creek's does (Victoria's Saint Louis River ended above the town and ran over Freedom Square).</summary>
        public static bool RiversNeedOutlet = true;

        /// <summary>
        /// The fall and the fall per metre from which a stream is a torrent. Taeschbach falls 0.25 per metre,
        /// the streams of the Lauterbrunnen valley that flooded it 0.17 to 0.80, Makawea Stream at Hanalei 0.43;
        /// Honolulu's valley streams, which hold their water, under 0.10.
        /// </summary>
        public const double TorrentFallMetres = 100d;
        public const double TorrentGradient = 0.15d;

        public static bool SteepAsATorrent(double fallMetres, double lengthMetres) =>
            fallMetres >= TorrentFallMetres && fallMetres >= TorrentGradient * lengthMetres;
        private const double CreekSourceSpacing = 600d;  // steep creeks drain between sources faster than rivers
        private const double ValleySearch = 24d;         // metres either side of a creek's mapped line to find the valley floor
        // Ticket-116: a creek point moves to lower ground only this much lower than its mapped line (twice the
        // surface's depth under the ground). Smaller dips are a street, a levee or noise beside a channelled
        // stream in a city (Honolulu: creeks moved onto the streets beside them put water under 154 roads).
        private const float ValleyDrop = 3f;
        private const int CreekGroundWindow = 3;         // samples either side for the ground a creek's surface stays under
        private const int WaterAreaReach = 2;            // cells: a stream end this close to a lake or river area joins it

        // Streams.
        public const float StreamDepth = 1.5f;
        private const float StreamFlat = 3f, StreamSideSlope = 0.5f, StreamCoastBed = 0.5f;

        /// <summary>How far from its line a dry stream channel is carved (flat bottom and sides), in game metres.</summary>
        internal const double StreamReach = StreamFlat + StreamDepth / StreamSideSlope;

        public static InlandResult Shape(TerrainGrid grid, WaterMap map, bool[] sea, bool hasSea, MapCoordinateContext context)
        {
            var plan = new Planner(grid, map, sea, hasSea, context);
            return plan.Run();
        }

        private sealed class Planner
        {
            private readonly WaterMap _map;
            private readonly bool[] _sea;
            private readonly bool _hasSea;
            private readonly MapCoordinateContext _context;
            private readonly int _n, _w;
            private readonly double _cell, _half, _spacing, _gridHalf;
            private readonly float[] _h;
            private float[] _ground = new float[0];
            private readonly float[] _seedSurface;
            private readonly int[] _label;
            private readonly bool[] _channelArea;
            private readonly int[] _seedOwner;            // index of the body whose channel seeded the cell, -1 for none
            private readonly List<float> _lakeSurfaces = new List<float>();
            private readonly List<InlandBody> _bodies = new List<InlandBody>();
            private readonly List<ReportEntry> _report = new List<ReportEntry>();
            private readonly List<ReportEntry> _skipped = new List<ReportEntry>();
            private readonly List<(List<Cs2HorizontalCoordinate> Points, ReportEntry Report)> _streamLines =
                new List<(List<Cs2HorizontalCoordinate>, ReportEntry)>();

            public Planner(TerrainGrid grid, WaterMap map, bool[] sea, bool hasSea, MapCoordinateContext context)
            {
                _map = map; _sea = sea; _hasSea = hasSea; _context = context;
                _n = map.Resolution; _cell = map.CellSizeMetres; _half = map.MapSizeMetres / 2d;
                _w = grid.Width; _spacing = grid.GridSpacingMeters; _gridHalf = _spacing * (_w - 1) / 2d;
                _h = new float[checked(grid.Width * grid.Height)];
                for (int row = 0; row < grid.Height; row++)
                    for (int column = 0; column < grid.Width; column++)
                        _h[row * _w + column] = grid[row, column];
                _seedSurface = new float[_n * _n];
                for (int i = 0; i < _seedSurface.Length; i++) _seedSurface[i] = float.NaN;
                _label = new int[_n * _n];
                _channelArea = new bool[_n * _n];
                _seedOwner = new int[_n * _n];
                for (int i = 0; i < _seedOwner.Length; i++) _seedOwner[i] = -1;
            }

            public InlandResult Run()
            {
                // Lines first: which river areas have a mapped course decides what is a lake.
                var channels = new List<Chain>();
                var streams = new List<(Chain Chain, ReportEntry Report)>();
                SortLines(channels, streams);
                var runs = new List<Run>();
                foreach (Chain chain in channels.OrderByDescending(c => c.Points.Count))
                    foreach (List<Cs2HorizontalCoordinate> points in Runs(chain.Points))
                    {
                        // A creek's mapped line already follows its valley; smoothing it would cut
                        // across the bends of a steep valley into its sides.
                        if (chain.Creek) FollowValleyFloor(points);
                        else SmoothPath(points);
                        runs.Add(new Run(chain, points));
                    }

                PlanLakes(runs);
                CoastMask? fineSea = null;
                if (_hasSea)
                {
                    // The shore follows the mapped polygons inside the 7 m cells (ticket #109).
                    if (_map.Fine != null) fineSea = SeaShaping.FineSea(_sea, _map.Classes, _n, _map.Fine);
                    var carved = SeaShaping.Carve(new TerrainGrid(_w, _h.Length / _w, _spacing, _h), _sea, _n, fineSea);
                    for (int row = 0; row < carved.Height; row++)
                        for (int column = 0; column < carved.Width; column++)
                            _h[row * _w + column] = carved[row, column];
                }
                // Channels follow the ground as it was before lake beds were cut into it.
                _ground = (float[])_h.Clone();
                CarveLakes(out List<List<int>> lakeCells, out float[] inside);
                foreach (var (run, report) in PlanRivers(runs)) CarveStream(run.Points, report);
                foreach (var (stream, report) in streams)
                    foreach (List<Cs2HorizontalCoordinate> points in Runs(stream.Points))
                        CarveStream(points, report);
                PlaceLakeSources(lakeCells, inside);
                FinishSources();

                var depths = new float[_n * _n];
                for (int c = 0; c < depths.Length; c++)
                {
                    if (float.IsNaN(_seedSurface[c])) continue;
                    double x = -_half + (c % _n + 0.5) * _cell, z = _half - (c / _n + 0.5) * _cell;
                    depths[c] = Math.Max(0f, _seedSurface[c] - HeightAt(x, z));
                }
                // Each body's planned water cells, for the end-of-Import check. Lakes are the first bodies, by label.
                for (int c = 0; c < depths.Length; c++)
                {
                    if (!(depths[c] > 0f)) continue;
                    int owner = _label[c] >= 0 ? _label[c] : _seedOwner[c];
                    if (owner >= 0) _bodies[owner].WaterCells.Add(c);
                }
                _report.AddRange(_skipped);
                var surfaces = new float[depths.Length];
                for (int c = 0; c < depths.Length; c++) surfaces[c] = depths[c] > 0f ? _seedSurface[c] : float.NaN;
                return new InlandResult(new TerrainGrid(_w, _h.Length / _w, _spacing, _h), _bodies, Compact(_report, new HashSet<string>(_bodies.Select(b => b.Feature))), depths)
                {
                    SeedSurfaces = surfaces,
                    StreamLines = _streamLines,
                    FineSea = fineSea
                };
            }

            /// <summary>
            /// Unnamed features with the same kind, outcome and reason become one counted entry
            /// when there are many of them, so the report stays readable. Planned water bodies stay listed.
            /// </summary>
            private static List<ReportEntry> Compact(List<ReportEntry> entries, HashSet<string> bodies)
            {
                const int many = 5;
                string? Kind(ReportEntry e)
                {
                    if (bodies.Contains(e.Feature)) return null;
                    int at = e.Feature.IndexOf(" at ", StringComparison.Ordinal);
                    return at > 0 && e.Feature.IndexOf(' ') == at ? e.Feature.Substring(0, at) : null;
                }
                var groups = entries.Where(e => Kind(e) != null).GroupBy(e => e.Outcome + "|" + Kind(e) + "|" + e.Reason)
                    .Where(g => g.Count() >= many).ToDictionary(g => g.Key, g => g.ToList());
                var result = new List<ReportEntry>();
                var done = new HashSet<string>();
                foreach (ReportEntry entry in entries)
                {
                    string? kind = Kind(entry);
                    string key = entry.Outcome + "|" + kind + "|" + entry.Reason;
                    if (kind == null || !groups.TryGetValue(key, out List<ReportEntry>? group)) { result.Add(entry); continue; }
                    if (!done.Add(key)) continue;
                    result.Add(new ReportEntry(entry.Outcome, kind + "s without a name", entry.Reason, group.Sum(e => e.Count)));
                }
                return result;
            }

            // ---- Lines --------------------------------------------------------------------

            private void SortLines(List<Chain> channels, List<(Chain Chain, ReportEntry Report)> streams)
            {
                var groups = new Dictionary<string, List<WaterLine>>();
                int smallLines = 0;
                var openTunnels = new Dictionary<string, double>();
                foreach (WaterLine line in _map.Lines)
                {
                    // A river or canal marked as a tunnel that runs over its own mapped open water is
                    // open: the vector tiles merge whole stretches of river with a short tunnel piece
                    // (the Inn through Innsbruck comes as a "tunnel" for kilometres).
                    bool tunnel = line.Tunnel;
                    if (tunnel && (line.Class == WaterwayClass.River || line.Class == WaterwayClass.Canal)
                        && OpenWaterShare(line.Points, out double length) >= OpenTunnelShare)
                    {
                        tunnel = false;
                        string label = (line.Class == WaterwayClass.River ? "River" : "Canal") + (line.Name.Length > 0 ? " " + line.Name : "");
                        openTunnels[label] = (openTunnels.TryGetValue(label, out double sum) ? sum : 0d) + length;
                    }
                    // Ditches and drains are too small for CS2 however they run, so they are only counted.
                    string group = line.Class == WaterwayClass.Ditch || line.Class == WaterwayClass.Drain ? "small"
                        : tunnel ? "tunnel"
                        : line.Intermittent ? "intermittent"
                        : line.Class == WaterwayClass.River || line.Class == WaterwayClass.Canal ? "channel"
                        : line.Class == WaterwayClass.Stream ? "stream"
                        : "other";
                    if (!groups.TryGetValue(group, out List<WaterLine>? list)) groups[group] = list = new List<WaterLine>();
                    list.Add(line);
                }
                foreach (KeyValuePair<string, List<WaterLine>> group in groups)
                    foreach (Chain chain in Stitch(group.Value))
                    {
                        if (!chain.Points.Any(Inside)) continue;
                        switch (group.Key)
                        {
                            case "channel": channels.Add(chain); break;
                            case "stream":
                                if (IsCreek(chain))
                                {
                                    chain.Creek = true;
                                    channels.Add(chain);
                                    break;
                                }
                                var report = new ReportEntry(Outcome.Approximated, Label(chain),
                                    "carved as a dry channel " + StreamDepth.ToString("0.#", CultureInfo.InvariantCulture)
                                    + " m deep; CS2 water cannot hold a stream this small (only named creeks at least "
                                    + MinimumCreekLength.ToString("0", CultureInfo.InvariantCulture) + " m long and streams joining two water areas get water)");
                                streams.Add((chain, report));
                                _report.Add(report);
                                break;
                            case "small":
                                smallLines++;
                                break;
                            case "tunnel":
                                _skipped.Add(new ReportEntry(Outcome.Skipped, Label(chain), "runs in a tunnel or culvert"));
                                break;
                            case "intermittent":
                                _skipped.Add(new ReportEntry(Outcome.Skipped, Label(chain), "intermittent: dry for part of the year"));
                                break;
                            default:
                                _skipped.Add(new ReportEntry(Outcome.Skipped, Label(chain), "not a river, canal or stream"));
                                break;
                        }
                    }
                foreach (KeyValuePair<string, double> open in openTunnels)
                    _report.Add(new ReportEntry(Outcome.Approximated, open.Key, "mapped as a tunnel for "
                        + open.Value.ToString("0", CultureInfo.InvariantCulture) + " m where its open water area is mapped; built as an open channel there"));
                if (_map.Zoom < 13)
                    _skipped.Add(new ReportEntry(Outcome.Skipped, "Streams", "the map area is so large that the water data was read at zoom "
                        + _map.Zoom + ", which carries no streams; none were carved"));
                if (smallLines > 0)
                    _skipped.Add(new ReportEntry(Outcome.Skipped, "Ditches and drains", "too small to show in CS2", smallLines));
                foreach (IGrouping<string, SkippedWaterArea> areas in _map.SkippedAreas.GroupBy(a => a.Kind + "|" + a.Reason))
                {
                    SkippedWaterArea first = areas.First();
                    _skipped.Add(areas.Count() == 1
                        ? new ReportEntry(Outcome.Skipped, AreaLabel(first.Kind) + " at " + Where(first.Where), first.Reason)
                        : new ReportEntry(Outcome.Skipped, AreaLabel(first.Kind) + " areas", first.Reason, areas.Count()));
                }
            }

            /// <summary>Share of the line inside the map that lies over mapped river or lake areas, and that length.</summary>
            private double OpenWaterShare(IReadOnlyList<Cs2HorizontalCoordinate> points, out double length)
            {
                int inside = 0, open = 0;
                for (int i = 0; i + 1 < points.Count; i++)
                {
                    Cs2HorizontalCoordinate a = points[i], b = points[i + 1];
                    int steps = Math.Max(1, (int)(Distance(a, b) / _cell));
                    for (int k = 0; k < steps; k++)
                    {
                        double t = k / (double)steps;
                        int cell = CellOf(a.X + (b.X - a.X) * t, a.Z + (b.Z - a.Z) * t);
                        if (cell < 0) continue;
                        inside++;
                        if (_map.Classes[cell] == WaterClass.River || _map.Classes[cell] == WaterClass.Lake) open++;
                    }
                }
                length = inside * _cell;
                return inside == 0 ? 0d : open / (double)inside;
            }

            /// <summary>
            /// A stream that gets water: a named one at least <see cref="MinimumCreekLength"/> long
            /// inside the map, or one of any name whose both ends join a lake or river area. The
            /// vector tiles carry no width for waterways, so length and name stand in for size.
            /// </summary>
            private bool IsCreek(Chain chain)
            {
                double length = 0;
                for (int i = 0; i + 1 < chain.Points.Count; i++)
                    if (Inside(chain.Points[i]) && Inside(chain.Points[i + 1])) length += Distance(chain.Points[i], chain.Points[i + 1]);
                if (length < MinimumNetworkLength) return false;
                if (chain.Name.Length > 0 && length >= MinimumCreekLength) return true;
                return NearWaterArea(chain.Points[0]) && NearWaterArea(chain.Points[chain.Points.Count - 1]);
            }

            private bool NearWaterArea(Cs2HorizontalCoordinate p)
            {
                int cell = CellOf(p.X, p.Z);
                if (cell < 0) return false;
                int r0 = cell / _n, c0 = cell % _n;
                for (int dr = -WaterAreaReach; dr <= WaterAreaReach; dr++)
                    for (int dc = -WaterAreaReach; dc <= WaterAreaReach; dc++)
                    {
                        int r = r0 + dr, c = c0 + dc;
                        if (r < 0 || c < 0 || r >= _n || c >= _n) continue;
                        WaterClass kind = _map.Classes[r * _n + c];
                        if (kind == WaterClass.Lake || kind == WaterClass.River) return true;
                    }
                return false;
            }

            /// <summary>
            /// Moves each inner point of a creek across its line to the lowest ground within
            /// <see cref="ValleySearch"/> m, then rounds the zigzags off lightly: the channel follows
            /// the valley floor the elevation data has, not the mapped line where the two disagree.
            /// The ends stay where they join a lake, a river or the map edge.
            /// </summary>
            private void FollowValleyFloor(List<Cs2HorizontalCoordinate> run)
            {
                Cs2HorizontalCoordinate[] source = run.ToArray();
                for (int i = 1; i + 1 < source.Length; i++)
                {
                    Cs2HorizontalCoordinate a = source[Math.Max(0, i - 2)], b = source[Math.Min(source.Length - 1, i + 2)];
                    double dx = b.X - a.X, dz = b.Z - a.Z, length = Math.Sqrt(dx * dx + dz * dz);
                    if (length < 1e-6) continue;
                    double nx = -dz / length, nz = dx / length;
                    Cs2HorizontalCoordinate p = source[i], best = p;
                    float own = HeightAt(p.X, p.Z), lowest = own;
                    for (double s = -ValleySearch; s <= ValleySearch; s += 3d)
                    {
                        var q = new Cs2HorizontalCoordinate(p.X + nx * s, p.Z + nz * s);
                        float h = HeightAt(q.X, q.Z);
                        if (h < lowest - 0.01f) { lowest = h; best = q; }
                    }
                    run[i] = own - lowest >= ValleyDrop ? best : p;
                }
                Cs2HorizontalCoordinate[] moved = run.ToArray();
                for (int i = 1; i + 1 < moved.Length; i++)
                {
                    int w = Math.Min(2, Math.Min(i, moved.Length - 1 - i));
                    double x = 0, z = 0;
                    for (int k = i - w; k <= i + w; k++) { x += moved[k].X; z += moved[k].Z; }
                    run[i] = new Cs2HorizontalCoordinate(x / (2 * w + 1), z / (2 * w + 1));
                }
            }

            private static string AreaLabel(string kind) =>
                kind == "swimming_pool" ? "Swimming pool"
                : kind.Length == 0 ? "Water area"
                : char.ToUpperInvariant(kind[0]) + kind.Substring(1).Replace('_', ' ');

            private string Label(Chain chain)
            {
                string kind = chain.Class == WaterwayClass.River ? "River" : chain.Class == WaterwayClass.Canal ? "Canal"
                    : chain.Class == WaterwayClass.Stream ? "Stream" : chain.Class == WaterwayClass.Ditch ? "Ditch"
                    : chain.Class == WaterwayClass.Drain ? "Drain" : "Waterway";
                return chain.Name.Length > 0 ? kind + " " + chain.Name : kind + " at " + Where(chain.Points.First(Inside));
            }

            private string Where(Cs2HorizontalCoordinate p)
            {
                Wgs84Coordinate g = _context.CS2ToReal(p);
                return g.LatitudeDegrees.ToString("0.0000", CultureInfo.InvariantCulture) + ", "
                    + g.LongitudeDegrees.ToString("0.0000", CultureInfo.InvariantCulture);
            }

            private bool Inside(Cs2HorizontalCoordinate p) => Math.Abs(p.X) < _half && Math.Abs(p.Z) < _half;

            /// <summary>
            /// Joins pieces whose ends meet, longest first so the main stream stays whole. Named
            /// pieces only join pieces of the same name, so a river does not turn into its tributary
            /// at a confluence; unnamed pieces join anything of the same class.
            /// </summary>
            private static List<Chain> Stitch(List<WaterLine> lines)
            {
                var pieces = lines.Where(l => l.Points.Count >= 2)
                    .Select(l => new Chain(l.Class, l.Name, new List<Cs2HorizontalCoordinate>(l.Points))).ToList();
                var ends = new Dictionary<long, List<Chain>>();
                foreach (Chain piece in pieces)
                {
                    AddEnd(piece.Points[0], piece);
                    AddEnd(piece.Points[piece.Points.Count - 1], piece);
                }

                pieces.Sort((a, b) => b.Points.Count.CompareTo(a.Points.Count));
                var chains = new List<Chain>();
                foreach (Chain piece in pieces)
                {
                    if (piece.Used) continue;
                    piece.Used = true;
                    var chain = new Chain(piece.Class, piece.Name, new List<Cs2HorizontalCoordinate>(piece.Points));
                    Extend(chain);
                    chain.Points.Reverse();
                    Extend(chain);
                    chains.Add(chain);
                }
                return chains;

                void AddEnd(Cs2HorizontalCoordinate p, Chain piece)
                {
                    long key = Bucket(p.X, p.Z, Snap);
                    if (!ends.TryGetValue(key, out List<Chain>? list)) ends[key] = list = new List<Chain>();
                    list.Add(piece);
                }

                void Extend(Chain chain)
                {
                    while (true)
                    {
                        Cs2HorizontalCoordinate tail = chain.Points[chain.Points.Count - 1];
                        Chain? next = Next(tail, chain);
                        if (next == null) return;
                        next.Used = true;
                        bool forward = Distance(next.Points[0], tail) <= Distance(next.Points[next.Points.Count - 1], tail);
                        if (forward) chain.Points.AddRange(next.Points.Skip(1));
                        else for (int i = next.Points.Count - 2; i >= 0; i--) chain.Points.Add(next.Points[i]);
                    }
                }

                Chain? Next(Cs2HorizontalCoordinate p, Chain chain)
                {
                    Chain? fallback = null;
                    for (int dx = -1; dx <= 1; dx++)
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            if (!ends.TryGetValue(Bucket(p.X + dx * Snap, p.Z + dz * Snap, Snap), out List<Chain>? list)) continue;
                            foreach (Chain way in list)
                            {
                                if (way.Used) continue;
                                if (Distance(way.Points[0], p) > Snap && Distance(way.Points[way.Points.Count - 1], p) > Snap) continue;
                                if (way.Name == chain.Name && (way.Class == chain.Class || way.Name.Length > 0)) return way;
                                if (fallback == null && way.Class == chain.Class && (way.Name.Length == 0 || chain.Name.Length == 0)) fallback = way;
                            }
                        }
                    if (fallback != null && chain.Name.Length == 0) chain.Name = fallback.Name;
                    return fallback;
                }
            }

            /// <summary>Evenly spaced samples, split wherever the line leaves the playable area.</summary>
            private List<List<Cs2HorizontalCoordinate>> Runs(List<Cs2HorizontalCoordinate> points)
            {
                var runs = new List<List<Cs2HorizontalCoordinate>>();
                List<Cs2HorizontalCoordinate>? run = null;
                double limit = _half - 16d;
                for (int i = 0; i + 1 < points.Count; i++)
                {
                    Cs2HorizontalCoordinate a = points[i], b = points[i + 1];
                    double dx = b.X - a.X, dz = b.Z - a.Z, length = Math.Sqrt(dx * dx + dz * dz);
                    int steps = Math.Max(1, (int)(length / Step));
                    bool last = i + 2 == points.Count;
                    for (int k = 0; k < steps + (last ? 1 : 0); k++)
                    {
                        double t = k / (double)steps, x = a.X + dx * t, z = a.Z + dz * t;
                        if (Math.Abs(x) < limit && Math.Abs(z) < limit)
                        {
                            if (run == null) runs.Add(run = new List<Cs2HorizontalCoordinate>());
                            run.Add(new Cs2HorizontalCoordinate(x, z));
                        }
                        else run = null;
                    }
                }
                runs.RemoveAll(r => r.Count < 2);
                return runs;
            }

            /// <summary>Moving average with the ends fixed: rounds corners and zigzags.</summary>
            private static void SmoothPath(List<Cs2HorizontalCoordinate> run)
            {
                for (int pass = 0; pass < PathPasses; pass++)
                {
                    Cs2HorizontalCoordinate[] source = run.ToArray();
                    for (int i = 1; i + 1 < source.Length; i++)
                    {
                        int w = Math.Min(PathWindow, Math.Min(i, source.Length - 1 - i));
                        double x = 0, z = 0;
                        for (int k = i - w; k <= i + w; k++) { x += source[k].X; z += source[k].Z; }
                        run[i] = new Cs2HorizontalCoordinate(x / (2 * w + 1), z / (2 * w + 1));
                    }
                }
            }

            // ---- Lakes ----------------------------------------------------------------------

            /// <summary>
            /// Labels the lakes: connected lake cells, plus river and dock areas that no mapped river
            /// or canal runs through (held level like a lake). Small, uneven and sea-level ones are
            /// reported and left out.
            /// </summary>
            private void PlanLakes(List<Run> runs)
            {
                WaterClass[] classes = _map.Classes;
                for (int i = 0; i < _label.Length; i++) _label[i] = -1;

                // River areas with a mapped course belong to that river.
                var riverComponent = new int[_n * _n];
                for (int i = 0; i < riverComponent.Length; i++) riverComponent[i] = -1;
                var touched = new List<bool>();
                var queue = new int[_n * _n];
                for (int start = 0; start < classes.Length; start++)
                {
                    if (classes[start] != WaterClass.River || _sea[start] || riverComponent[start] >= 0) continue;
                    int id = touched.Count;
                    touched.Add(false);
                    Flood(start, v => classes[v] == WaterClass.River && !_sea[v] && riverComponent[v] < 0, v => riverComponent[v] = id, queue);
                }
                var onRun = new bool[_n * _n];
                foreach (Run run in runs)
                    foreach (Cs2HorizontalCoordinate p in run.Points)
                    {
                        int c = CellOf(p.X, p.Z);
                        if (c < 0) continue;
                        if (!run.Chain.Creek) onRun[c] = true; // a lake on a creek stays a lake (Mirror Lake on Tenaya Creek)
                        if (riverComponent[c] >= 0) touched[riverComponent[c]] = true;
                    }
                // Canals are often mapped as lake areas. Narrow lake water that a river or canal runs
                // along is that channel's water; wide basins it opens into stay lakes.
                if (runs.Count > 0)
                {
                    float[] lakeInside = Chamfer(i => classes[i] != WaterClass.Lake, null, out _);
                    float[] widest = MaximumFilter(lakeInside, (int)Math.Ceiling(ChannelAreaHalfWidth / _cell));
                    Func<int, bool> narrow = v => classes[v] == WaterClass.Lake && !_sea[v] && widest[v] * _cell <= ChannelAreaHalfWidth;
                    for (int c = 0; c < onRun.Length; c++)
                        if (onRun[c] && !_channelArea[c] && narrow(c))
                            Flood(c, v => !_channelArea[v] && narrow(v), v => _channelArea[v] = true, queue);
                }

                var scratch = new List<float>();
                var visited = new bool[_n * _n];
                int ponds = 0, smallAreas = 0;
                for (int start = 0; start < classes.Length; start++)
                {
                    if (visited[start] || _sea[start] || _channelArea[start]) continue;
                    bool lake = classes[start] == WaterClass.Lake;
                    bool standing = classes[start] == WaterClass.River && riverComponent[start] >= 0 && !touched[riverComponent[start]];
                    if (!lake && !standing) continue;
                    var cells = new List<int>();
                    Flood(start, v => !visited[v] && !_sea[v] && !_channelArea[v] && (lake ? classes[v] == WaterClass.Lake : riverComponent[v] == riverComponent[start]),
                        v => { visited[v] = true; cells.Add(v); }, queue);

                    // The elevation data is roughly flat over water; its median is the surface.
                    scratch.Clear();
                    int step = Math.Max(1, cells.Count / 4000);
                    for (int i = 0; i < cells.Count; i += step) scratch.Add(CellHeight(cells[i]));
                    scratch.Sort();
                    float surface = scratch[scratch.Count / 2];
                    float spread = scratch[scratch.Count * 9 / 10] - scratch[scratch.Count / 10];
                    double area = cells.Count * _cell * _cell;
                    string where = Where(CellCentre(cells[cells.Count / 2]));
                    string name = (lake ? (area < MinimumLakeAreaSquareMetres ? "Pond" : "Lake") : "Water area") + " at " + where;

                    if (_hasSea && surface < SeaLevelLake)
                    {
                        foreach (int c in cells) _sea[c] = true;
                        _report.Add(new ReportEntry(Outcome.Built, name, "at sea level: filled by the sea"));
                        continue;
                    }
                    if (area < MinimumLakeAreaSquareMetres)
                    {
                        if (lake) ponds++; else smallAreas++;
                        continue;
                    }
                    if (spread > MaximumSurfaceSpread)
                    {
                        _skipped.Add(new ReportEntry(Outcome.Skipped, name, "the elevation data over it varies by "
                            + spread.ToString("0", CultureInfo.InvariantCulture) + " m, so its water level is unknown"));
                        continue;
                    }
                    int id = _lakeSurfaces.Count;
                    foreach (int c in cells) _label[c] = id;
                    _lakeSurfaces.Add(surface);
                    _bodies.Add(new InlandBody(WaterBodyKind.Lake, name, surface, lake ? Outcome.Built : Outcome.Approximated,
                        lake ? string.Empty : "a river or dock area with no mapped course: held level like a lake") { Cells = cells.Count });
                }
                const string tooSmall = "each smaller than the 1.5 ha CS2 water needs to hold a lake";
                if (ponds > 0) _skipped.Add(new ReportEntry(Outcome.Skipped, "Ponds under 1.5 ha", tooSmall, ponds));
                if (smallAreas > 0) _skipped.Add(new ReportEntry(Outcome.Skipped, "River and dock areas under 1.5 ha with no mapped course", tooSmall, smallAreas));
            }

            private void Flood(int start, Func<int, bool> accept, Action<int> take, int[] queue)
            {
                int head = 0, tail = 0;
                take(start);
                queue[tail++] = start;
                while (head < tail)
                {
                    int c = queue[head++];
                    int r = c / _n, k = c % _n;
                    if (k > 0) Visit(c - 1);
                    if (k < _n - 1) Visit(c + 1);
                    if (r > 0) Visit(c - _n);
                    if (r < _n - 1) Visit(c + _n);
                }

                void Visit(int v)
                {
                    if (!accept(v)) return;
                    take(v);
                    queue[tail++] = v;
                }
            }

            /// <summary>Carves each lake's bed below its surface and raises a low bank around it.</summary>
            private void CarveLakes(out List<List<int>> lakeCells, out float[] inside)
            {
                lakeCells = new List<List<int>>();
                for (int i = 0; i < _lakeSurfaces.Count; i++) lakeCells.Add(new List<int>());
                for (int c = 0; c < _label.Length; c++)
                    if (_label[c] >= 0)
                    {
                        lakeCells[_label[c]].Add(c);
                        _seedSurface[c] = _lakeSurfaces[_label[c]];
                    }
                inside = Chamfer(i => _label[i] < 0, null, out _);
                if (_lakeSurfaces.Count == 0) return;
                float[] outside = Chamfer(i => _label[i] >= 0, _label, out int[] nearest);
                WaterClass[] classes = _map.Classes;
                for (int row = 0; row < _h.Length / _w; row++)
                    for (int column = 0; column < _w; column++)
                    {
                        double x = -_gridHalf + column * _spacing, z = _gridHalf - row * _spacing;
                        int c = CellOf(x, z);
                        if (c < 0 || _sea[c]) continue;
                        int i = row * _w + column;
                        int lake = _label[c];
                        if (lake >= 0)
                        {
                            float d = Bilinear(inside, (x + _half) / _cell - 0.5, (_half - z) / _cell - 0.5) * (float)_cell;
                            float depth = Math.Min(LakeMaximumDepth, LakeShoreDepth + d * LakeSlope);
                            _h[i] = Math.Min(_h[i], _lakeSurfaces[lake] - depth);
                        }
                        else if (classes[c] == WaterClass.None && outside[c] <= BankCells && nearest[c] >= 0)
                        {
                            _h[i] = Math.Max(_h[i], _lakeSurfaces[nearest[c]] + BankHeight);
                        }
                    }
            }

            /// <summary>
            /// Sources inside each lake, deepest point first, until it is covered. Within the overall
            /// limit every lake gets its first source before any lake gets a second, largest lakes first.
            /// </summary>
            private void PlaceLakeSources(List<List<int>> lakeCells, float[] inside)
            {
                List<InlandBody> lakes = _bodies.Where(b => b.Kind == WaterBodyKind.Lake).ToList();
                var candidates = new List<List<InlandSource>>();
                for (int lake = 0; lake < lakes.Count; lake++)
                {
                    List<int> cells = lakeCells[lake];
                    cells.Sort((a, b) => inside[b].CompareTo(inside[a]));
                    var covered = new HashSet<int>();
                    var list = new List<InlandSource>();
                    foreach (int c in cells)
                    {
                        if (list.Count >= MaximumSourcesPerLake) break;
                        if (covered.Contains(c)) continue;
                        float radius = Math.Min(MaximumSourceRadius, inside[c] * (float)_cell);
                        if (radius < MinimumSourceRadius || (list.Count > 0 && radius < MinimumExtraRadius))
                        {
                            if (list.Count > 0) break;
                            radius = MinimumSourceRadius; // a small lake still gets one source
                        }
                        Cs2HorizontalCoordinate p = CellCentre(c);
                        list.Add(new InlandSource(p.X, p.Z, radius, lakes[lake].Surface));
                        int reach = (int)Math.Ceiling(radius * SourceCoverage / _cell);
                        int r0 = c / _n, c0 = c % _n;
                        for (int dr = -reach; dr <= reach; dr++)
                            for (int dc = -reach; dc <= reach; dc++)
                            {
                                int r = r0 + dr, k = c0 + dc;
                                if (r < 0 || k < 0 || r >= _n || k >= _n || dr * dr + dc * dc > reach * reach) continue;
                                covered.Add(r * _n + k);
                            }
                    }
                    candidates.Add(list);
                }

                int[] order = Enumerable.Range(0, lakes.Count).OrderByDescending(i => lakes[i].Cells).ToArray();
                int total = 0;
                for (int round = 0; round < 2; round++)
                    foreach (int lake in order)
                    {
                        List<InlandSource> list = candidates[lake];
                        int from = round == 0 ? 0 : 1, to = round == 0 ? Math.Min(1, list.Count) : list.Count;
                        for (int k = from; k < to && total < MaximumLakeSources; k++, total++) lakes[lake].Sources.Add(list[k]);
                    }
                foreach (InlandBody lake in lakes)
                    if (lake.Sources.Count == 0) lake.SetOutcome(Outcome.Approximated, "no water source of its own: the source limit was reached; seeded with water only");
            }

            // ---- Rivers and canals ------------------------------------------------------------

            /// <summary>Levels the network, carves the channels and places sources; returns the runs too short to hold water.</summary>
            private List<(Run Run, ReportEntry Report)> PlanRivers(List<Run> runs)
            {
                var dropped = new List<(Run, ReportEntry)>();
                if (runs.Count == 0) return dropped;
                var nodes = new Dictionary<long, int>();
                List<Node> network = BuildNetwork(runs, nodes);
                float[] riverInside = Chamfer(i => _map.Classes[i] != WaterClass.River && !_channelArea[i], null, out _);

                var carve = new float[_h.Length];
                var raise = new float[_h.Length];
                for (int i = 0; i < carve.Length; i++) { carve[i] = float.MaxValue; raise[i] = float.MinValue; }
                int sources = 0;
                var reported = new Dictionary<InlandBody, Run>();
                foreach (Run run in runs)
                {
                    List<Cs2HorizontalCoordinate> points = run.Points;
                    Node first = network[nodes[NodeKey(points[0])]];
                    if (first.Dropped)
                    {
                        var report = new ReportEntry(Outcome.Approximated, Label(run.Chain), first.NoOutlet
                            ? "it reaches no sea, lake, river or map edge where its water could leave (it ends on land or in a culvert), and CS2 water would fill its end and spread over the ground below: carved as a dry channel"
                            : "its waterways in the map add up to less than "
                                + MinimumNetworkLength.ToString("0", CultureInfo.InvariantCulture) + " m, too short to hold CS2 water: carved as a dry channel");
                        dropped.Add((run, report));
                        _report.Add(report);
                        continue;
                    }
                    // A stream too steep for CS2 water: held in level steps, it stands many metres deep on the slope and
                    // spills into the valley (Taesch; Lauterbrunnen's falls; Makawea Stream at Hanalei).
                    if (run.Chain.Creek && SteepAsATorrent(
                        Math.Abs(first.Level - network[nodes[NodeKey(points[points.Count - 1])]].Level),
                        Enumerable.Range(1, points.Count - 1).Sum(i => Distance(points[i - 1], points[i]))))
                    {
                        var report = new ReportEntry(Outcome.Approximated, Label(run.Chain),
                            "a mountain torrent: CS2 water cannot run down a slope this steep, it pools on the way and floods the valley below: carved as a dry channel");
                        dropped.Add((run, report));
                        _report.Add(report);
                        continue;
                    }
                    // Water runs from the higher end, as the network says.
                    if (network[nodes[NodeKey(points[0])]].Level < network[nodes[NodeKey(points[points.Count - 1])]].Level) points.Reverse();
                    var levels = new float[points.Count];
                    for (int i = 0; i < points.Count; i++) levels[i] = network[nodes[NodeKey(points[i])]].Level;
                    // A run that winds back across its own network could otherwise climb between nodes.
                    for (int i = 1; i < levels.Length; i++) levels[i] = Math.Min(levels[i], levels[i - 1]);
                    InlandBody body = PlanChannel(run, levels, riverInside, carve, raise, ref sources);
                    _bodies.Add(body);
                }

                for (int row = 0; row < _h.Length / _w; row++)
                    for (int column = 0; column < _w; column++)
                    {
                        int i = row * _w + column;
                        float h = _h[i];
                        if (raise[i] > h)
                        {
                            // Banks stop at open water: only channels and dry ground take them.
                            int c = CellOf(-_gridHalf + column * _spacing, _gridHalf - row * _spacing);
                            bool open = c >= 0 && (_sea[c] || _label[c] >= 0);
                            if (!open) h = raise[i];
                        }
                        if (carve[i] < h) h = carve[i];
                        _h[i] = h;
                    }
                return dropped;
            }

            private static long NodeKey(Cs2HorizontalCoordinate p) => Bucket(p.X, p.Z, NodeSize);

            // Ticket-123: how far from the sea, a lake, a mapped river area or another run a creek's lowest point may lie and still run into it.
            private const double DrainReach = 40d;

            private bool BesideWater(double x, double z)
            {
                int cell = CellOf(x, z);
                if (cell < 0) return false;
                int reach = (int)Math.Ceiling(DrainReach / _cell), r0 = cell / _n, c0 = cell % _n;
                for (int dr = -reach; dr <= reach; dr++)
                    for (int dc = -reach; dc <= reach; dc++)
                    {
                        int r = r0 + dr, c = c0 + dc;
                        if (r < 0 || c < 0 || r >= _n || c >= _n) continue;
                        int i = r * _n + c;
                        WaterClass kind = _map.Classes[i];
                        if (_sea[i] || _label[i] >= 0 || kind == WaterClass.Ocean || kind == WaterClass.River || kind == WaterClass.Lake) return true;
                    }
                return false;
            }

            /// <summary>
            /// Joins all the rivers into one graph and gives every node a height that only ever
            /// falls towards the sea or lake it flows into, however the data came split up.
            /// </summary>
            private List<Node> BuildNetwork(List<Run> runs, Dictionary<long, int> nodes)
            {
                var network = new List<Node>();
                var scratch = new List<float>(2 * ProfileWindow + 1);
                foreach (Run run in runs)
                {
                    List<Cs2HorizontalCoordinate> points = run.Points;
                    var raw = new float[points.Count];
                    for (int i = 0; i < points.Count; i++) raw[i] = HeightAt(_ground, points[i].X, points[i].Z);
                    int previous = -1;
                    for (int i = 0; i < points.Count; i++)
                    {
                        // Median of the ground around the point: spikes do not count.
                        // Ticket #89: as many samples on each side, so at a run's end on a slope the window
                        // does not reach only downhill (Innsbruck's Ramsbach rose 160 m above its level there).
                        scratch.Clear();
                        int window = Math.Min(ProfileWindow, Math.Min(i, points.Count - 1 - i));
                        for (int k = i - window; k <= i + window; k++) scratch.Add(raw[k]);
                        scratch.Sort();
                        int node = NodeAt(points[i]);
                        Node item = network[node];
                        item.Level = Math.Min(item.Level, scratch[scratch.Count / 2]);
                        int cell = CellOf(points[i].X, points[i].Z);
                        if (cell >= 0 && _sea[cell])
                        {
                            item.Outlet = true;
                            item.Level = Math.Min(item.Level, BelowGround);
                        }
                        int lake = cell >= 0 ? _label[cell] : -1;
                        if (lake >= 0)
                        {
                            item.Outlet = true;
                            item.Level = Math.Min(item.Level, _lakeSurfaces[lake] + BelowGround);
                        }
                        if (previous >= 0) Link(previous, node);
                        previous = node;
                    }
                }

                // Pieces that end next to each other are the same river.
                foreach (Run run in runs)
                    foreach (Cs2HorizontalCoordinate end in new[] { run.Points[0], run.Points[run.Points.Count - 1] })
                        for (int dx = -1; dx <= 1; dx++)
                            for (int dz = -1; dz <= 1; dz++)
                                if (nodes.TryGetValue(NodeKey(new Cs2HorizontalCoordinate(end.X + dx * NodeSize, end.Z + dz * NodeSize)), out int other))
                                    Link(nodes[NodeKey(end)], other);

                // Connected networks: too short overall is the only reason to leave one out.
                var stack = new Stack<int>();
                int components = 0;
                for (int i = 0; i < network.Count; i++)
                {
                    if (network[i].Component >= 0) continue;
                    network[i].Component = components;
                    stack.Push(i);
                    while (stack.Count > 0)
                        foreach (int next in network[stack.Pop()].Links)
                            if (network[next].Component < 0)
                            {
                                network[next].Component = components;
                                stack.Push(next);
                            }
                    components++;
                }
                var lengths = new double[components];
                foreach (Run run in runs) lengths[network[nodes[NodeKey(run.Points[0])]].Component] += run.Points.Count * Step;

                // Water leaves the map where a run reaches its edge; a network that reaches no sea,
                // lake or edge flows out at its lowest point.
                // Ticket #89: only an end in the lower half of its network's ground is where water leaves;
                // a higher one is where it comes in (Monaco's Le Fossan enters at the north edge and ends in
                // a culvert: with the edge for its outlet the whole stream was filled to the edge's level).
                double edge = _half - 16d - 2d * Step;
                var middle = new float[components];
                foreach (IGrouping<int, Node> component in network.GroupBy(n => n.Component))
                {
                    float[] levels = component.Select(n => n.Level).OrderBy(l => l).ToArray();
                    middle[component.Key] = levels[levels.Length / 2];
                }
                foreach (Run run in runs)
                    foreach (Cs2HorizontalCoordinate end in new[] { run.Points[0], run.Points[run.Points.Count - 1] })
                        if (Math.Abs(end.X) >= edge || Math.Abs(end.Z) >= edge)
                        {
                            Node item = network[nodes[NodeKey(end)]];
                            if (item.Level <= middle[item.Component]) item.Outlet = true;
                        }
                var lowest = new int[components];
                var hasOutlet = new bool[components];
                for (int i = 0; i < components; i++) lowest[i] = -1;
                for (int i = 0; i < network.Count; i++)
                {
                    Node item = network[i];
                    item.Dropped = lengths[item.Component] < MinimumNetworkLength;
                    if (item.Outlet) hasOutlet[item.Component] = true;
                    if (lowest[item.Component] < 0 || item.Level < network[lowest[item.Component]].Level) lowest[item.Component] = i;
                }
                // Ticket-123: creeks whose water can leave nowhere (they end on land, often at a long culvert)
                // stay dry: CS2 sources keep pumping, so the water would fill the channel's end and spread
                // over the streets below (Honolulu's Pauoa Stream ran over Pali Highway).
                var allCreek = new bool[components];
                for (int i = 0; i < components; i++) allCreek[i] = true;
                foreach (Run run in runs) if (!run.Chain.Creek) allCreek[network[nodes[NodeKey(run.Points[0])]].Component] = false;
                // Its lowest point beside the sea, a lake, a mapped river area or another network's run is where it runs into that.
                var drains = new bool[components];
                for (int c = 0; c < components; c++)
                {
                    if (hasOutlet[c] || !(allCreek[c] || RiversNeedOutlet) || lowest[c] < 0) continue;
                    Node low = network[lowest[c]];
                    drains[c] = (_hasSea && low.Level - BelowGround <= NoSourceBelow) || BesideWater(low.X, low.Z)
                        || runs.Any(r => network[nodes[NodeKey(r.Points[0])]].Component != c
                            && r.Points.Any(p => (p.X - low.X) * (p.X - low.X) + (p.Z - low.Z) * (p.Z - low.Z) <= DrainReach * DrainReach));
                }
                foreach (Node item in network)
                    if (!item.Dropped && !hasOutlet[item.Component] && (allCreek[item.Component] || RiversNeedOutlet) && !drains[item.Component]) item.Dropped = item.NoOutlet = true;

                // Priority flood from the outlets, lowest first: each node takes the higher of its own
                // ground and the level it is reached at plus the minimum fall. Water then runs downhill
                // towards an outlet everywhere, and pits in the elevation data fill to where they
                // would spill instead of dragging everything downstream of them into a trench.
                var queue = new SortedSet<KeyValuePair<float, int>>(Comparer<KeyValuePair<float, int>>.Create((a, b) =>
                    a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Value.CompareTo(b.Value)));
                for (int i = 0; i < network.Count; i++)
                {
                    Node item = network[i];
                    if (item.Outlet || (!hasOutlet[item.Component] && lowest[item.Component] == i))
                    {
                        item.Seen = true;
                        queue.Add(new KeyValuePair<float, int>(item.Level, i));
                    }
                }
                while (queue.Count > 0)
                {
                    KeyValuePair<float, int> head = queue.Min;
                    queue.Remove(head);
                    foreach (int next in network[head.Value].Links)
                    {
                        Node item = network[next];
                        if (item.Seen) continue;
                        item.Seen = true;
                        item.Level = Math.Max(item.Level, head.Key + MinimumFall);
                        queue.Add(new KeyValuePair<float, int>(item.Level, next));
                    }
                }
                if (_hasSea)
                    foreach (Node item in network)
                        if (item.Level < BelowGround) item.Level = BelowGround; // the surface meets the sea, not below it
                return network;

                int NodeAt(Cs2HorizontalCoordinate p)
                {
                    long key = NodeKey(p);
                    if (!nodes.TryGetValue(key, out int index))
                    {
                        index = network.Count;
                        nodes[key] = index;
                        network.Add(new Node { X = p.X, Z = p.Z });
                    }
                    return index;
                }

                void Link(int a, int b)
                {
                    if (a == b || network[a].Links.Contains(b)) return;
                    network[a].Links.Add(b);
                    network[b].Links.Add(a);
                }
            }

            /// <summary>
            /// Carves one run's channel: a flat bed, a slope up to the mapped edge of the water so it
            /// fills the whole width, banks above the water, sources every 1200 m.
            /// </summary>
            private InlandBody PlanChannel(Run run, float[] levels, float[] riverInside, float[] carve, float[] raise, ref int sources)
            {
                List<Cs2HorizontalCoordinate> points = run.Points;
                var raw = new float[points.Count];
                for (int i = 0; i < points.Count; i++) raw[i] = HeightAt(_ground, points[i].X, points[i].Z);
                float[] profile = MovingAverage(levels, ProfileSmooth);
                float[] ground = MovingAverage(raw, ProfileSmooth); // how far banks are cut back, without lumps
                bool creek = run.Chain.Creek;
                if (creek)
                {
                    // Where a steep creek levels out (a canyon opening into a flat valley) the smoothed
                    // profile rides above the valley floor, and the water would stand on raised banks
                    // across the valley. A creek's profile stays under the ground along it, falling only.
                    var scratch = new List<float>(2 * CreekGroundWindow + 1);
                    for (int i = 0; i < points.Count; i++)
                    {
                        scratch.Clear();
                        for (int k = Math.Max(0, i - CreekGroundWindow); k <= Math.Min(points.Count - 1, i + CreekGroundWindow); k++) scratch.Add(raw[k]);
                        scratch.Sort();
                        int cell = CellOf(points[i].X, points[i].Z);
                        float floor = cell >= 0 && _label[cell] >= 0 ? levels[i] : scratch[scratch.Count / 2];
                        profile[i] = Math.Min(Math.Min(profile[i], levels[i]), floor);
                        if (i > 0) profile[i] = Math.Min(profile[i], profile[i - 1]);
                    }
                }

                float width = Math.Max(MinimumChannelWidth, (run.Chain.Class == WaterwayClass.Canal ? DefaultCanalWidth : DefaultRiverWidth) * (float)_context.HorizontalScale);
                var mapped = new float[points.Count];
                int measured = 0;
                for (int i = 0; i < points.Count; i++)
                {
                    int c = CellOf(points[i].X, points[i].Z);
                    float inside = c >= 0 ? riverInside[c] : 0f;
                    if (inside > 0) measured++;
                    mapped[i] = Math.Min(MaximumChannelWidth, Math.Max(width, 2f * inside * (float)_cell));
                }
                mapped = MovingAverage(mapped, WidthWindow);

                var body = new InlandBody(run.Chain.Class == WaterwayClass.Canal ? WaterBodyKind.Canal : WaterBodyKind.River, Label(run.Chain), profile[0] - BelowGround,
                    Outcome.Built, string.Empty) { Creek = creek };
                double spacing = creek ? CreekSourceSpacing : SourceSpacing;
                double sinceSource = spacing;
                double px = _spacing;
                bool capped = false;
                for (int i = 0; i < points.Count; i++)
                {
                    Cs2HorizontalCoordinate p = points[i];
                    if (i > 0) sinceSource += Distance(points[i - 1], p);
                    float surface = profile[i] - BelowGround;
                    body.Course.Add(new InlandCoursePoint(p.X, p.Z, surface));
                    int cell = CellOf(p.X, p.Z);
                    if (cell >= 0 && _label[cell] >= 0) continue;

                    float here = mapped[i];
                    float depth = Math.Max(MinimumDepth, Math.Min(MaximumDepth, DepthBase + here * DepthPerWidth));
                    bool atSea = _hasSea && surface <= NoSourceBelow;
                    float bed = surface - depth, crest = surface + Freeboard;
                    // A flat bed, then a straight slope up: the water meets it at the mapped edge, so
                    // it fills the whole width. Thin rivers need a steeper slope to fit.
                    float underwater = Math.Max(CutSlope, depth / Math.Max(1f, here / 2f - MinimumFlat));
                    float half = here / 2f - depth / underwater;
                    if (half < MinimumFlat) half = MinimumFlat;
                    float toShore = depth / underwater;
                    float toCrest = toShore + Freeboard / CutSlope;
                    // Far enough to reach the ground where the river runs below it, so no cliff is left.
                    float cut = Math.Min(MaximumCut, toShore + Math.Max(0f, ground[i] - surface) / CutSlope + 4f);
                    double reach = half + Math.Max(cut, toCrest + FillReach);

                    int c0 = (int)Math.Floor((p.X - reach + _gridHalf) / px), c1 = (int)Math.Ceiling((p.X + reach + _gridHalf) / px);
                    int r0 = (int)Math.Floor((_gridHalf - p.Z - reach) / px), r1 = (int)Math.Ceiling((_gridHalf - p.Z + reach) / px);
                    for (int r = Math.Max(0, r0); r <= Math.Min(_h.Length / _w - 1, r1); r++)
                        for (int c = Math.Max(0, c0); c <= Math.Min(_w - 1, c1); c++)
                        {
                            double x = -_gridHalf + c * px, z = _gridHalf - r * px;
                            double ddx = x - p.X, ddz = z - p.Z;
                            float d = (float)Math.Sqrt(ddx * ddx + ddz * ddz);
                            if (d > reach) continue;
                            int pixel = r * _w + c;
                            float outward = Math.Max(0f, d - half);
                            if (outward <= cut)
                            {
                                float target = outward <= toShore ? bed + outward * underwater : surface + (outward - toShore) * CutSlope;
                                if (target < carve[pixel])
                                {
                                    carve[pixel] = target;
                                    if (target < surface)
                                    {
                                        int seed = CellOf(x, z);
                                        if (seed >= 0 && !_sea[seed] && _label[seed] < 0 && !(_seedSurface[seed] >= surface))
                                        {
                                            _seedSurface[seed] = surface;
                                            _seedOwner[seed] = _bodies.Count; // this run's body is added next
                                        }
                                    }
                                }
                            }
                            if (outward >= toCrest && outward <= toCrest + FillReach)
                            {
                                float bank = crest - (outward - toCrest) * FillSlope;
                                if (bank > raise[pixel]) raise[pixel] = bank;
                            }
                        }

                    if (sinceSource >= spacing && !atSea)
                    {
                        if (sources >= MaximumRiverSources) { capped = true; continue; }
                        sinceSource = 0;
                        sources++;
                        body.Sources.Add(new InlandSource(p.X, p.Z, Math.Max(MinimumRiverSourceRadius, here / 2f), surface));
                    }
                }

                var notes = new List<string>();
                if (creek && measured * 2 < points.Count)
                    notes.Add("a creek: given a channel " + width.ToString("0", CultureInfo.InvariantCulture) + " m wide along its valley floor, wider than the stream, as the game's 7 m water cells hold nothing narrower");
                else if (measured * 2 < points.Count)
                    notes.Add("no water area is mapped along most of it, so it was given a channel " + width.ToString("0", CultureInfo.InvariantCulture) + " m wide");
                else if (mapped.Min() <= MinimumChannelWidth + 0.01f)
                    notes.Add("narrow stretches widened to the " + MinimumChannelWidth.ToString("0", CultureInfo.InvariantCulture) + " m CS2 water needs");
                if (body.Sources.Count == 0)
                    notes.Add(capped ? "no water source of its own: the source limit was reached; seeded with water and fed by its network"
                        : "no water source of its own: at sea level, the sea fills it");
                if (notes.Count > 0) body.SetOutcome(Outcome.Approximated, string.Join("; ", notes));
                return body;
            }

            // ---- Streams ------------------------------------------------------------------

            /// <summary>A shallow dry channel along the line, a flat bottom and gentle sides, never raising the ground.</summary>
            private void CarveStream(List<Cs2HorizontalCoordinate> points, ReportEntry report)
            {
                _streamLines.Add((new List<Cs2HorizontalCoordinate>(points), report));
                var raw = new float[points.Count];
                for (int i = 0; i < points.Count; i++) raw[i] = HeightAt(points[i].X, points[i].Z);
                var scratch = new List<float>(2 * ProfileWindow + 1);
                double reach = StreamFlat + StreamDepth / StreamSideSlope;
                for (int i = 0; i < points.Count; i++)
                {
                    Cs2HorizontalCoordinate p = points[i];
                    int cell = CellOf(p.X, p.Z);
                    if (cell < 0 || _sea[cell] || _label[cell] >= 0 || !float.IsNaN(_seedSurface[cell])) continue;
                    scratch.Clear();
                    for (int k = Math.Max(0, i - 2); k <= Math.Min(points.Count - 1, i + 2); k++) scratch.Add(raw[k]);
                    scratch.Sort();
                    float bed = scratch[scratch.Count / 2] - StreamDepth;
                    // On a coast a dry channel stays above sea level, or the sea would run into it.
                    if (_hasSea) bed = Math.Max(bed, StreamCoastBed);
                    int c0 = (int)Math.Floor((p.X - reach + _gridHalf) / _spacing), c1 = (int)Math.Ceiling((p.X + reach + _gridHalf) / _spacing);
                    int r0 = (int)Math.Floor((_gridHalf - p.Z - reach) / _spacing), r1 = (int)Math.Ceiling((_gridHalf - p.Z + reach) / _spacing);
                    for (int r = Math.Max(0, r0); r <= Math.Min(_h.Length / _w - 1, r1); r++)
                        for (int c = Math.Max(0, c0); c <= Math.Min(_w - 1, c1); c++)
                        {
                            double ddx = -_gridHalf + c * _spacing - p.X, ddz = _gridHalf - r * _spacing - p.Z;
                            double d = Math.Sqrt(ddx * ddx + ddz * ddz);
                            if (d > reach) continue;
                            float target = bed + (float)Math.Max(0d, d - StreamFlat) * StreamSideSlope;
                            int pixel = r * _w + c;
                            if (target < _h[pixel]) _h[pixel] = target;
                        }
                }
            }

            // ---- Finishing --------------------------------------------------------------------

            /// <summary>Each source's bed is the carved ground under it; a source left without water above its bed is dropped.</summary>
            private void FinishSources()
            {
                foreach (InlandBody body in _bodies)
                {
                    foreach (InlandSource s in body.Sources) s.Bed = HeightAt(s.X, s.Z);
                    body.Sources.RemoveAll(s => !(s.Bed < s.Surface - 0.5f));
                    if (body.Sources.Count == 0 && body.Outcome == Outcome.Built)
                        body.SetOutcome(Outcome.Approximated, "no place deep enough for a water source: seeded with water only");
                }
                foreach (InlandBody body in _bodies)
                {
                    string reason = body.Reason;
                    string summary = body.Kind == WaterBodyKind.Lake
                        ? "surface " + body.Surface.ToString("0.0", CultureInfo.InvariantCulture) + " m (real), bed carved, " + body.Sources.Count + " water source(s)"
                        : "levelled channel, " + body.Sources.Count + " water source(s)";
                    _report.Add(new ReportEntry(body.Outcome, body.Feature, reason.Length > 0 ? summary + "; " + reason : summary));
                }
            }

            // ---- Grid helpers -------------------------------------------------------------------

            private int CellOf(double x, double z)
            {
                if (x < -_half || x > _half || z < -_half || z > _half) return -1;
                int column = Math.Min(_n - 1, (int)Math.Floor((x + _half) / _cell));
                int row = Math.Min(_n - 1, (int)Math.Floor((_half - z) / _cell));
                return row * _n + column;
            }

            private Cs2HorizontalCoordinate CellCentre(int c) =>
                new Cs2HorizontalCoordinate(-_half + (c % _n + 0.5) * _cell, _half - (c / _n + 0.5) * _cell);

            private float CellHeight(int c)
            {
                Cs2HorizontalCoordinate p = CellCentre(c);
                return HeightAt(p.X, p.Z);
            }

            /// <summary>Bilinear height of the working grid at a point.</summary>
            private float HeightAt(double x, double z) => HeightAt(_h, x, z);

            private float HeightAt(float[] _h, double x, double z)
            {
                int rows = _h.Length / _w;
                double fc = Math.Max(0d, Math.Min(_w - 1, (x + _gridHalf) / _spacing));
                double fr = Math.Max(0d, Math.Min(rows - 1, (_gridHalf - z) / _spacing));
                int c = Math.Min((int)fc, _w - 2), r = Math.Min((int)fr, rows - 2);
                float ax = (float)(fc - c), ay = (float)(fr - r);
                int i = r * _w + c;
                float top = _h[i] + (_h[i + 1] - _h[i]) * ax;
                float bottom = _h[i + _w] + (_h[i + _w + 1] - _h[i + _w]) * ax;
                return top + (bottom - top) * ay;
            }

            private float Bilinear(float[] m, double fx, double fy)
            {
                fx = Math.Max(0d, Math.Min(_n - 1, fx));
                fy = Math.Max(0d, Math.Min(_n - 1, fy));
                int ix = Math.Min((int)fx, _n - 2), iy = Math.Min((int)fy, _n - 2);
                float ax = (float)(fx - ix), ay = (float)(fy - iy);
                int i = iy * _n + ix;
                float top = m[i] + (m[i + 1] - m[i]) * ax;
                float bottom = m[i + _n] + (m[i + _n + 1] - m[i + _n]) * ax;
                return top + (bottom - top) * ay;
            }

            /// <summary>The largest value within a square window of the given radius, in cells (separable).</summary>
            private float[] MaximumFilter(float[] values, int radius)
            {
                int n = _n;
                var across = new float[values.Length];
                var result = new float[values.Length];
                for (int r = 0; r < n; r++)
                    for (int c = 0; c < n; c++)
                    {
                        float m = 0f;
                        for (int k = Math.Max(0, c - radius); k <= Math.Min(n - 1, c + radius); k++) m = Math.Max(m, values[r * n + k]);
                        across[r * n + c] = m;
                    }
                for (int r = 0; r < n; r++)
                    for (int c = 0; c < n; c++)
                    {
                        float m = 0f;
                        for (int k = Math.Max(0, r - radius); k <= Math.Min(n - 1, r + radius); k++) m = Math.Max(m, across[k * n + c]);
                        result[r * n + c] = m;
                    }
                return result;
            }

            /// <summary>Two-pass chamfer distance in cells to the nearest seed cell; also carries the seed's label when given.</summary>
            private float[] Chamfer(Func<int, bool> seed, int[]? labels, out int[] nearest)
            {
                const float diagonal = 1.41421356f;
                int n = _n;
                var d = new float[n * n];
                int[] near = new int[n * n];
                for (int i = 0; i < d.Length; i++)
                {
                    bool s = seed(i);
                    d[i] = s ? 0f : float.MaxValue;
                    near[i] = s && labels != null ? labels[i] : -1;
                }
                for (int r = 0; r < n; r++)
                    for (int c = 0; c < n; c++)
                    {
                        int i = r * n + c;
                        if (c > 0) Relax(i, i - 1, 1f);
                        if (r > 0)
                        {
                            Relax(i, i - n, 1f);
                            if (c > 0) Relax(i, i - n - 1, diagonal);
                            if (c < n - 1) Relax(i, i - n + 1, diagonal);
                        }
                    }
                for (int r = n - 1; r >= 0; r--)
                    for (int c = n - 1; c >= 0; c--)
                    {
                        int i = r * n + c;
                        if (c < n - 1) Relax(i, i + 1, 1f);
                        if (r < n - 1)
                        {
                            Relax(i, i + n, 1f);
                            if (c < n - 1) Relax(i, i + n + 1, diagonal);
                            if (c > 0) Relax(i, i + n - 1, diagonal);
                        }
                    }
                nearest = near;
                return d;

                void Relax(int i, int j, float w)
                {
                    if (d[j] == float.MaxValue) return;
                    float v = d[j] + w;
                    if (v < d[i]) { d[i] = v; near[i] = near[j]; }
                }
            }
        }

        private static float[] MovingAverage(float[] values, int window)
        {
            var output = new float[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                float sum = 0;
                int count = 0;
                // Ticket #89: as many values on each side, so a slope is not pulled down (or up) at the ends.
                int reach = Math.Min(window, Math.Min(i, values.Length - 1 - i));
                for (int k = i - reach; k <= i + reach; k++) { sum += values[k]; count++; }
                output[i] = sum / count;
            }
            return output;
        }

        private static long Bucket(double x, double z, double size) =>
            ((long)Math.Floor(x / size) << 32) ^ (uint)(long)Math.Floor(z / size);

        private static double Distance(Cs2HorizontalCoordinate a, Cs2HorizontalCoordinate b)
        {
            double dx = a.X - b.X, dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dz * dz);
        }

        private sealed class Chain
        {
            public Chain(WaterwayClass kind, string name, List<Cs2HorizontalCoordinate> points) { Class = kind; Name = name; Points = points; }
            public WaterwayClass Class { get; }
            public string Name { get; set; }
            public List<Cs2HorizontalCoordinate> Points { get; }
            public bool Used { get; set; }

            /// <summary>A stream planned with water like a river (<see cref="IsCreek"/>).</summary>
            public bool Creek { get; set; }
        }

        private sealed class Run
        {
            public Run(Chain chain, List<Cs2HorizontalCoordinate> points) { Chain = chain; Points = points; }
            public Chain Chain { get; }
            public List<Cs2HorizontalCoordinate> Points { get; }
        }

        private sealed class Node
        {
            public float Level = float.MaxValue;   // ground under the river, then its worked-out profile
            public bool Outlet;
            public bool Dropped;
            public bool NoOutlet;                  // dropped because its water could leave nowhere (ticket-123)
            public double X, Z;                    // the first point that made the node
            public int Component = -1;
            public bool Seen;
            public readonly List<int> Links = new List<int>();
        }
    }

    /// <summary>The planned inland water in real metres, before the vertical fit, and the carved terrain.</summary>
    internal sealed class InlandResult
    {
        public InlandResult(TerrainGrid grid, List<InlandBody> bodies, List<ReportEntry> report, float[] seedDepths)
        {
            Grid = grid; Bodies = bodies; Report = report; SeedDepths = seedDepths;
        }

        /// <summary>The terrain with the sea, lakes, channels and streams carved, in real metres.</summary>
        public TerrainGrid Grid { get; }
        public List<InlandBody> Bodies { get; }

        /// <summary>One entry per water feature: lakes, rivers, canals, streams, and everything skipped.</summary>
        public List<ReportEntry> Report { get; }

        /// <summary>Planned water depth per water-map cell (row 0 north) in real metres; 0 where none.</summary>
        public float[] SeedDepths { get; }

        /// <summary>Planned water surface per water-map cell in real metres; NaN where no water is planned.</summary>
        public float[] SeedSurfaces { get; set; } = new float[0];

        /// <summary>Each carved dry channel and the Import report entry that explains the decision.</summary>
        public List<(List<Cs2HorizontalCoordinate> Points, ReportEntry Report)> StreamLines { get; set; } =
            new List<(List<Cs2HorizontalCoordinate>, ReportEntry)>();

        /// <summary>The sea the terrain was carved for, finer than the water map; null when there is no sea or no fine water data.</summary>
        public CoastMask? FineSea { get; set; }
    }

    internal sealed class InlandBody
    {
        public InlandBody(WaterBodyKind kind, string feature, float surface, Outcome outcome, string reason)
        {
            Kind = kind; Feature = feature; Surface = surface; Outcome = outcome; Reason = reason;
        }

        public WaterBodyKind Kind { get; }
        public string Feature { get; }

        /// <summary>Real metres; for a river, its surface where it enters the map.</summary>
        public float Surface { get; }
        public Outcome Outcome { get; private set; }
        public string Reason { get; private set; }
        public List<InlandSource> Sources { get; } = new List<InlandSource>();

        /// <summary>For a lake, the water-map cells it covers.</summary>
        public int Cells { get; set; }

        /// <summary>A stream planned with water (a creek): the water check also reads the ground beside it, to see a flood.</summary>
        public bool Creek { get; set; }
        public List<InlandCoursePoint> Course { get; } = new List<InlandCoursePoint>();

        /// <summary>The water-map cells planned to hold this body's water (seed depth above 0).</summary>
        public List<int> WaterCells { get; } = new List<int>();

        public void SetOutcome(Outcome outcome, string reason)
        {
            Outcome = outcome;
            Reason = Reason.Length > 0 ? Reason + "; " + reason : reason;
        }
    }

    internal sealed class InlandSource
    {
        public InlandSource(double x, double z, float radius, float surface) { X = x; Z = z; Radius = radius; Surface = surface; }
        public double X { get; }
        public double Z { get; }
        public float Radius { get; }
        public float Surface { get; }

        /// <summary>The carved ground under the source, real metres.</summary>
        public float Bed { get; set; }
    }

    internal readonly struct InlandCoursePoint
    {
        public InlandCoursePoint(double x, double z, float surface) { X = x; Z = z; Surface = surface; }
        public double X { get; }
        public double Z { get; }
        public float Surface { get; }
    }
}
