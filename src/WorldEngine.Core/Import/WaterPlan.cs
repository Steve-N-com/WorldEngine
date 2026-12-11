using System;
using System.Collections.Generic;
using System.Linq;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// The water Layer as plain data: a sea mask over the playable area, the water bodies to
    /// create, and the water depth to seed directly into the simulation. The sea is held by the
    /// game's own sea level, so it has no water sources; lakes, rivers and canals carry sources
    /// that hold them at their level. Carving is already in the terrain plan.
    /// </summary>
    public sealed class WaterPlan
    {
        private readonly bool[] _sea;
        private readonly float[]? _seedDepths;
        private readonly float[]? _seedSurfaces;
        private readonly Water.CoastMask? _fineSea;
        private const int InlandBlockSize = 16;
        private readonly bool[]? _inlandBlocks;
        private readonly int _inlandBlocksPerSide;
        private readonly bool _hasSeaMask;

        // Resolve equal water levels in the same order before and after the road repairs.
        internal int[]? RoadRepairFlowOrder { get; set; }
        internal WaterSpreadResult? RoadGradeForecast { get; set; }
        internal TerrainPlan? GroundBeforeRoadGrading { get; set; }

        /// <param name="seedDepths">Water depth in metres per cell (row 0 north) to place directly, 0 where none; null for none at all.</param>
        /// <param name="seedSurfaces">Planned water surface relative to sea level per cell, NaN where none; null for none at all.</param>
        /// <param name="dryChannels">The lines of the streams carved as dry channels; null for none.</param>
        public WaterPlan(int resolution, double mapSizeMetres, bool[] sea, IEnumerable<WaterBody> bodies, float[]? seedDepths = null, float[]? seedSurfaces = null,
            IEnumerable<IReadOnlyList<CoursePoint>>? dryChannels = null, Water.CoastMask? fineSea = null)
            : this(dryChannels?.Select(course => (course, (ReportEntry?)null)), resolution, mapSizeMetres, sea, bodies, seedDepths, seedSurfaces, fineSea)
        {
        }

        internal WaterPlan(IEnumerable<(IReadOnlyList<CoursePoint> Course, ReportEntry? Report)>? dryChannels,
            int resolution, double mapSizeMetres, bool[] sea, IEnumerable<WaterBody> bodies,
            float[]? seedDepths = null, float[]? seedSurfaces = null, Water.CoastMask? fineSea = null)
        {
            _fineSea = fineSea;
            _dryChannels = dryChannels?.ToArray() ?? Array.Empty<(IReadOnlyList<CoursePoint>, ReportEntry?)>();
            DryChannels = _dryChannels.Select(c => c.Course).ToArray();
            if (seedSurfaces != null && seedSurfaces.Length != (sea?.Length ?? 0))
                throw new ArgumentException("The seed surfaces must hold resolution x resolution cells.", nameof(seedSurfaces));
            _seedSurfaces = seedSurfaces;
            if (resolution < 1) throw new ArgumentOutOfRangeException(nameof(resolution));
            if (double.IsNaN(mapSizeMetres) || double.IsInfinity(mapSizeMetres) || mapSizeMetres <= 0)
                throw new ArgumentOutOfRangeException(nameof(mapSizeMetres));
            if (sea == null || sea.Length != checked(resolution * resolution))
                throw new ArgumentException("The sea mask must hold resolution x resolution cells.", nameof(sea));
            if (seedDepths != null && seedDepths.Length != sea.Length)
                throw new ArgumentException("The seed depths must hold resolution x resolution cells.", nameof(seedDepths));
            Resolution = resolution;
            MapSizeMetres = mapSizeMetres;
            _sea = sea;
            _seedDepths = seedDepths;
            _hasSeaMask = fineSea != null || Array.IndexOf(sea, true) >= 0;
            if (_seedDepths != null || _seedSurfaces != null)
            {
                // Road planning can clear or lower seeds, so an initially empty block stays empty.
                _inlandBlocksPerSide = (resolution - 1) / InlandBlockSize + 1;
                _inlandBlocks = new bool[_inlandBlocksPerSide * _inlandBlocksPerSide];
                for (int r = 0; r < resolution; r++)
                    for (int c = 0; c < resolution; c++)
                        if (HasInlandSeed(r * resolution + c))
                            _inlandBlocks[r / InlandBlockSize * _inlandBlocksPerSide + c / InlandBlockSize] = true;
            }
            Bodies = (bodies ?? throw new ArgumentNullException(nameof(bodies))).ToArray();
            HasSea = Bodies.Any(b => b.Kind == WaterBodyKind.Sea);
            HasInlandWater = Bodies.Any(b => b.Kind != WaterBodyKind.Sea);
        }

        /// <summary>True when the plan has lakes, rivers or canals to fill.</summary>
        public bool HasInlandWater { get; }

        /// <summary>
        /// Planned depth of lake, river or canal water at a point, in metres, to seed straight into
        /// the water simulation; 0 on land, on dry stream channels and on the sea (the game fills
        /// the sea). Points are CS2 metres from the map centre (x east, z north).
        /// </summary>
        public double SeedDepthAt(double x, double z)
        {
            int cell = CellAt(x, z);
            return cell < 0 || _seedDepths == null ? 0d : _seedDepths[cell];
        }

        /// <summary>
        /// Planned water surface of lake, river or canal water at a point, relative to sea level in
        /// game metres; NaN where none is planned. Filling a cell up to this over the ground the game
        /// has at the end of the Import keeps the planned level even where a later Layer changed the
        /// ground (a road across a bank).
        /// </summary>
        public double SeedSurfaceAt(double x, double z)
        {
            int cell = CellAt(x, z);
            return cell < 0 || _seedSurfaces == null ? double.NaN : _seedSurfaces[cell];
        }

        internal float SeedSurfaceAtCell(int cell) => _seedSurfaces == null ? float.NaN : _seedSurfaces[cell];

        /// <summary>
        /// The lines of the streams carved as shallow dry channels (no water is placed in them, but
        /// the game's water can run along them), in CS2 metres; their surface heights are NaN.
        /// </summary>
        public IReadOnlyList<IReadOnlyList<CoursePoint>> DryChannels { get; }

        private readonly IReadOnlyList<(IReadOnlyList<CoursePoint> Course, ReportEntry? Report)> _dryChannels;
        private Dictionary<(int, int), List<(CoursePoint A, CoursePoint B, ReportEntry? Report)>>? _channelGrid;
        private const double ChannelGridMetres = 64d;

        /// <summary>How far either side of its line a dry stream channel is carved, in CS2 metres.</summary>
        public static double DryChannelHalfWidthMetres => Water.InlandWater.StreamReach;

        /// <summary>
        /// The distance from a point to the nearest dry stream channel's carved edge (0 inside it), or
        /// infinity when none lies within <paramref name="within"/> metres of it.
        /// </summary>
        public double DistanceToDryChannel(double x, double z, double within) =>
            DistanceToDryChannel(x, z, within, out _);

        // Only a decision linked to a channel that covers this point can account for the cell.
        internal double DistanceToDryChannel(double x, double z, double within, out ReportEntry? report)
        {
            report = null;
            if (_dryChannels.Count == 0) return double.PositiveInfinity;
            if (_channelGrid == null)
            {
                var grid = new Dictionary<(int, int), List<(CoursePoint, CoursePoint, ReportEntry?)>>();
                foreach (var (line, decision) in _dryChannels)
                    for (int i = 0; i + 1 < line.Count; i++)
                    {
                        CoursePoint a = line[i], b = line[i + 1];
                        for (int gx = (int)Math.Floor(Math.Min(a.X, b.X) / ChannelGridMetres); gx <= (int)Math.Floor(Math.Max(a.X, b.X) / ChannelGridMetres); gx++)
                            for (int gz = (int)Math.Floor(Math.Min(a.Z, b.Z) / ChannelGridMetres); gz <= (int)Math.Floor(Math.Max(a.Z, b.Z) / ChannelGridMetres); gz++)
                            {
                                if (!grid.TryGetValue((gx, gz), out var list)) grid.Add((gx, gz), list = new List<(CoursePoint, CoursePoint, ReportEntry?)>());
                                list.Add((a, b, decision));
                            }
                    }
                _channelGrid = grid;
            }
            double reach = within + DryChannelHalfWidthMetres, best = double.PositiveInfinity;
            double bestReported = DryChannelHalfWidthMetres;
            for (int gx = (int)Math.Floor((x - reach) / ChannelGridMetres); gx <= (int)Math.Floor((x + reach) / ChannelGridMetres); gx++)
                for (int gz = (int)Math.Floor((z - reach) / ChannelGridMetres); gz <= (int)Math.Floor((z + reach) / ChannelGridMetres); gz++)
                {
                    if (!_channelGrid.TryGetValue((gx, gz), out var list)) continue;
                    foreach (var (a, b, decision) in list)
                    {
                        double dx = b.X - a.X, dz = b.Z - a.Z, l2 = dx * dx + dz * dz;
                        double t = l2 > 0 ? Math.Max(0, Math.Min(1, ((x - a.X) * dx + (z - a.Z) * dz) / l2)) : 0;
                        double ex = a.X + dx * t - x, ez = a.Z + dz * t - z;
                        double distance = Math.Sqrt(ex * ex + ez * ez);
                        best = Math.Min(best, distance);
                        if (decision != null && distance <= bestReported)
                        {
                            bestReported = distance;
                            report = decision;
                        }
                    }
                }
            double edge = Math.Max(0, best - DryChannelHalfWidthMetres);
            return edge <= within ? edge : double.PositiveInfinity;
        }

        /// <summary>True when the point is sea or planned lake, river or canal water; false on dry stream channels.</summary>
        public bool IsWaterAt(double x, double z)
        {
            int cell = CellAt(x, z);
            if (cell < 0) return false;
            bool sea = _fineSea != null ? _fineSea.At(x, z, MapSizeMetres) : _sea[cell];
            return sea || (_seedDepths != null && _seedDepths[cell] > 0f);
        }

        /// <summary>
        /// Ticket-122: takes the planned lake, river or canal water out of every cell that comes within
        /// <paramref name="radius"/> metres of a point (never the sea); returns the cells cleared.
        /// </summary>
        internal int ClearAround(double x, double z, double radius)
        {
            int cleared = 0;
            foreach (int cell in InlandCellsAround(x, z, radius))
            {
                if (_seedDepths != null) _seedDepths[cell] = 0f;
                if (_seedSurfaces != null) _seedSurfaces[cell] = float.NaN;
                cleared++;
            }
            return cleared;
        }

        /// <summary>Ticket-122: the highest planned lake, river or canal surface in the cells within <paramref name="radius"/> metres of a point, or minus infinity.</summary>
        internal double HighestSurfaceAround(double x, double z, double radius)
        {
            var bounds = InlandBounds(x, z, radius);
            if (!MayHaveInlandSeed(bounds)) return double.NegativeInfinity;
            double best = double.NegativeInfinity;
            foreach (int cell in InlandCellsAround(x, z, radius, bounds))
            {
                double surface = _seedSurfaces != null ? _seedSurfaces[cell] : double.NaN;
                // A cell with depth but no surface still holds water: its surface is unknown, so it only counts as water.
                best = Math.Max(best, double.IsNaN(surface) ? double.MinValue : surface);
            }
            return best;
        }

        // The cells with planned lake, river or canal water (not the sea) that come within the radius of a point.
        private IEnumerable<int> InlandCellsAround(double x, double z, double radius)
        {
            var bounds = InlandBounds(x, z, radius);
            // The caller can clear cells as it visits them. No other cell's eligibility changes.
            return MayHaveInlandSeed(bounds) ? InlandCellsAround(x, z, radius, bounds) : Array.Empty<int>();
        }

        private (int C0, int C1, int R0, int R1) InlandBounds(double x, double z, double radius)
        {
            double half = MapSizeMetres / 2d, size = CellSizeMetres;
            int c0 = Math.Max(0, (int)Math.Floor((x - radius + half) / size)), c1 = Math.Min(Resolution - 1, (int)Math.Floor((x + radius + half) / size));
            int r0 = Math.Max(0, (int)Math.Floor((half - z - radius) / size)), r1 = Math.Min(Resolution - 1, (int)Math.Floor((half - z + radius) / size));
            return (c0, c1, r0, r1);
        }

        private bool MayHaveInlandSeed((int C0, int C1, int R0, int R1) bounds)
        {
            if (_inlandBlocks == null || bounds.C0 > bounds.C1 || bounds.R0 > bounds.R1) return false;
            for (int r = bounds.R0 / InlandBlockSize; r <= bounds.R1 / InlandBlockSize; r++)
                for (int c = bounds.C0 / InlandBlockSize; c <= bounds.C1 / InlandBlockSize; c++)
                    if (_inlandBlocks[r * _inlandBlocksPerSide + c]) return true;
            return false;
        }

        private bool HasInlandSeed(int cell) => !_sea[cell]
            && ((_seedDepths != null && _seedDepths[cell] > 0f) || (_seedSurfaces != null && !float.IsNaN(_seedSurfaces[cell])));

        // Reject a dry control box before generating samples along the curve. Points on the east
        // and south boundaries belong to the last cell, as in IsWaterAt.
        internal bool MayCrossWater(RoadSubmission s)
        {
            if (_hasSeaMask) return true;
            if (_seedDepths == null) return false;
            var (minX, minZ, maxX, maxZ) = RoadsFinish.Bounds(s, 1e-7);
            double half = MapSizeMetres / 2d, size = CellSizeMetres;
            if (maxX < -half || minX > half || maxZ < -half || minZ > half) return false;
            int Index(double coordinate) => Math.Max(0, Math.Min(Resolution - 1, (int)Math.Floor(coordinate / size)));
            return MayHaveInlandSeed((Index(minX + half), Index(maxX + half), Index(half - maxZ), Index(half - minZ)));
        }

        private IEnumerable<int> InlandCellsAround(double x, double z, double radius, (int C0, int C1, int R0, int R1) bounds)
        {
            double half = MapSizeMetres / 2d, size = CellSizeMetres;
            var (c0, c1, r0, r1) = bounds;
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                {
                    int cell = r * Resolution + c;
                    if (!HasInlandSeed(cell)) continue;
                    // The nearest point of the cell to (x, z).
                    double nx = Math.Max(c * size - half, Math.Min((c + 1) * size - half, x));
                    double nz = Math.Max(half - (r + 1) * size, Math.Min(half - r * size, z));
                    if ((nx - x) * (nx - x) + (nz - z) * (nz - z) <= radius * radius) yield return cell;
                }
        }

        // Ticket-122: the channels narrowed beside a road, by water body (ChannelGiveWay).
        internal Dictionary<WaterBody, (double Metres, SortedSet<string> Roads)> Narrowed { get; } = new Dictionary<WaterBody, (double, SortedSet<string>)>();
        internal HashSet<string> StreamsEndingAtRoads { get; } = new HashSet<string>(StringComparer.Ordinal);

        // Steep creeks left dry because their channel would be narrowed beside roads for a long way (ChannelGiveWay): feature, metres and roads.
        internal List<(string Feature, double Fall, double Metres, SortedSet<string> Roads)> DriedBesideRoads { get; } = new List<(string, double, double, SortedSet<string>)>();

        /// <summary>Takes a body's planned water and sources away; its carved channel stays, dry.</summary>
        internal void Dry(WaterBody body)
        {
            foreach (int cell in body.SeedCells)
            {
                if (_seedDepths != null) _seedDepths[cell] = 0f;
                if (_seedSurfaces != null) _seedSurfaces[cell] = float.NaN;
            }
            Bodies = Bodies.Where(b => b != body).ToArray();
        }


        internal void EndStreamAtRoads(WaterBody body, IReadOnlyList<(RoadPoint At, double Radius)> crossings)
        {
            int cleared = 0;
            foreach (var crossing in crossings)
                cleared += ClearAround(crossing.At.X, crossing.At.Z, crossing.Radius);
            if (cleared == 0) return;
            StreamsEndingAtRoads.Add(body.Feature);
            bool ReachesRoad(WaterSource source) => crossings.Any(c =>
            {
                double dx = source.X - c.At.X, dz = source.Z - c.At.Z, reach = source.RadiusMetres + c.Radius;
                return dx * dx + dz * dz <= reach * reach;
            });
            var trimmed = new WaterBody(body.Kind, body.Feature, body.SurfaceMetres, body.Sources.Where(s => !ReachesRoad(s)), body.Course,
                body.CheckPoints.Where(p => SeedDepthAt(p.X, p.Z) > 0), body.OutsidePoints, body.PlannedCells - cleared) { SeedCells = body.SeedCells };
            Bodies = Bodies.Select(b => b == body ? trimmed : b).ToArray();
        }

        // Retain the bed, sources and check points. Reduce only the cells this reach owns, and
        // leave at least a metre of depth at every edited cell on the final graded terrain.
        internal double LowerOutlet(WaterBody body, CoursePoint end, double reduction, double reach, TerrainPlan terrain)
        {
            if (_seedSurfaces == null || _seedDepths == null) return 0d;
            const double minimumDepth = 1.25d;
            double strongest = 0d;
            foreach (int cell in body.SeedCells)
            {
                if (float.IsNaN(_seedSurfaces[cell])) continue;
                RoadPoint p = CellCentre(cell / Resolution, cell % Resolution, Resolution);
                double room = Math.Min(_seedDepths[cell], _seedSurfaces[cell] - terrain.HeightAt(p.X, p.Z)) - minimumDepth;
                double drop = Math.Min(room, RequestedDrop(p.X, p.Z));
                if (drop <= 0.05d) continue;
                _seedSurfaces[cell] -= (float)drop;
                _seedDepths[cell] -= (float)drop;
                strongest = Math.Max(strongest, drop);
            }
            if (strongest == 0d) return 0d;
            IEnumerable<WaterSource> sources = body.Sources.Select(s =>
            {
                double drop = Math.Min(strongest, Math.Min(RequestedDrop(s.X, s.Z), s.SurfaceMetres - s.BedMetres - minimumDepth));
                return drop > 0.05d ? new WaterSource(s.X, s.Z, s.RadiusMetres, s.BedMetres, s.SurfaceMetres - drop) : s;
            });
            var replacement = new WaterBody(body.Kind, body.Feature, body.SurfaceMetres, sources,
                body.Course.Select(p =>
                {
                    int cell = InlandSeedAt(p.X, p.Z);
                    return cell >= 0 && RequestedDrop(p.X, p.Z) > 0d
                        ? new CoursePoint(p.X, p.Z, Math.Min(p.SurfaceMetres, _seedSurfaces[cell])) : p;
                }),
                body.CheckPoints.Select(p => new WaterCheckPoint(p.X, p.Z, SeedDepthAt(p.X, p.Z))),
                body.OutsidePoints, body.PlannedCells) { SeedCells = body.SeedCells };
            Bodies = Bodies.Select(b => b == body ? replacement : b).ToArray();
            return strongest;

            double RequestedDrop(double x, double z)
            {
                double dx = x - end.X, dz = z - end.Z;
                return reduction * Math.Max(0d, Math.Min(1d, 4d * (1d - Math.Sqrt(dx * dx + dz * dz) / reach)));
            }
        }

        internal bool TryDryOutlet(WaterBody body, CoursePoint end, double reach, Func<bool> forecastClears)
        {
            if (_seedSurfaces == null || _seedDepths == null || body.Sources.Any(s => Distance(s.X, s.Z) <= reach + s.RadiusMetres)) return false;
            var dry = new Dictionary<int, (float Depth, float Surface)>();
            foreach (int cell in body.SeedCells)
            {
                RoadPoint at = CellCentre(cell / Resolution, cell % Resolution, Resolution);
                if (Distance(at.X, at.Z) <= reach && _seedDepths[cell] > 0d)
                    dry.Add(cell, (_seedDepths[cell], _seedSurfaces[cell]));
            }
            if (dry.Count == 0) return false;
            var outside = body.CheckPoints.Where(p => dry.ContainsKey(CellAt(p.X, p.Z))).ToArray();
            if (outside.Length > body.CheckPoints.Count(p => SeedDepthAt(p.X, p.Z) >= WaterCoverage.WetDepthMetres) * 0.05d) return false;

            bool clears = false;
            foreach (int cell in dry.Keys)
            {
                _seedDepths[cell] = 0f;
                _seedSurfaces[cell] = float.NaN;
            }
            try { clears = forecastClears(); }
            finally
            {
                if (!clears)
                    foreach (var prior in dry)
                    {
                        _seedDepths[prior.Key] = prior.Value.Depth;
                        _seedSurfaces[prior.Key] = prior.Value.Surface;
                    }
            }
            if (!clears) return false;

            var trimmed = new WaterBody(body.Kind, body.Feature, body.SurfaceMetres, body.Sources, body.Course,
                body.CheckPoints.Except(outside), body.OutsidePoints.Concat(outside.Select(p => new WaterCheckPoint(p.X, p.Z, 0d))),
                body.PlannedCells - dry.Count) { SeedCells = body.SeedCells };
            Bodies = Bodies.Select(b => b == body ? trimmed : b).ToArray();
            return true;

            double Distance(double x, double z)
            {
                double dx = x - end.X, dz = z - end.Z;
                return Math.Sqrt(dx * dx + dz * dz);
            }
        }

        private int CellAt(double x, double z)
        {
            double half = MapSizeMetres / 2d;
            if (x < -half || x > half || z < -half || z > half || double.IsNaN(x) || double.IsNaN(z)) return -1;
            int column = Math.Min(Resolution - 1, (int)Math.Floor((x + half) / CellSizeMetres));
            int row = Math.Min(Resolution - 1, (int)Math.Floor((half - z) / CellSizeMetres));
            return row * Resolution + column;
        }

        /// <summary>Cells per side of the square mask over the playable area.</summary>
        public int Resolution { get; }

        /// <summary>Width of the playable area in CS2 metres.</summary>
        public double MapSizeMetres { get; }

        public double CellSizeMetres => MapSizeMetres / Resolution;

        // A quick rejection of road samples far from any planned water. Exact distances use the masks below.
        internal bool[] WetBlocks(int cellsPerBlock)
        {
            int n = (Resolution + cellsPerBlock - 1) / cellsPerBlock;
            var blocks = new bool[n * n];
            for (int r = 0; r < Resolution; r++)
                for (int c = 0; c < Resolution; c++)
                {
                    int cell = r * Resolution + c;
                    if (_sea[cell] || (_seedSurfaces != null && !float.IsNaN(_seedSurfaces[cell])))
                        blocks[r / cellsPerBlock * n + c / cellsPerBlock] = true;
                }
            return blocks;
        }

        internal bool WetBlockNear(bool[] wetBlocks, int cellsPerBlock, RoadPoint p, double reach)
        {
            double size = CellSizeMetres * cellsPerBlock, half = MapSizeMetres / 2;
            int blocks = (Resolution + cellsPerBlock - 1) / cellsPerBlock;
            int c0 = (int)Math.Floor((p.X + half - reach) / size), c1 = (int)Math.Floor((p.X + half + reach) / size);
            int r0 = (int)Math.Floor((half - p.Z - reach) / size), r1 = (int)Math.Floor((half - p.Z + reach) / size);
            for (int r = Math.Max(0, r0); r <= Math.Min(blocks - 1, r1); r++)
                for (int c = Math.Max(0, c0); c <= Math.Min(blocks - 1, c1); c++)
                    if (wetBlocks[r * blocks + c]) return true;
            return false;
        }

        internal (double Distance, double Surface) NearestInlandSurface(double x, double z, double reach)
        {
            if (_seedSurfaces == null) return (double.PositiveInfinity, double.NegativeInfinity);
            var bounds = CellBounds(x, z, reach, Resolution);
            double best = double.PositiveInfinity, surface = double.NegativeInfinity;
            for (int r = bounds.Top; r <= bounds.Bottom; r++)
                for (int c = bounds.Left; c <= bounds.Right; c++)
                {
                    float height = _seedSurfaces[r * Resolution + c];
                    if (float.IsNaN(height)) continue;
                    double distance = CellDistanceSquared(x, z, r, c, CellSizeMetres);
                    if (distance > reach * reach || distance > best) continue;
                    if (distance < best || height < surface) surface = height;
                    best = distance;
                }
            return (Math.Sqrt(best), surface);
        }

        internal bool SupportsSeedBed(double x, double z, double terrainSpacing, HashSet<int>? reclaimed = null)
        {
            if (_seedSurfaces == null) return false;
            var bounds = CellBounds(x, z, terrainSpacing, Resolution);
            double size = CellSizeMetres, half = MapSizeMetres / 2;
            for (int r = bounds.Top; r <= bounds.Bottom; r++)
                for (int c = bounds.Left; c <= bounds.Right; c++)
                    if (!float.IsNaN(_seedSurfaces[r * Resolution + c]) && reclaimed?.Contains(r * Resolution + c) != true
                        && Math.Abs(x - ((c + 0.5) * size - half)) < terrainSpacing
                        && Math.Abs(z - (half - (r + 0.5) * size)) < terrainSpacing) return true;
            return false;
        }

        private (int Top, int Bottom, int Left, int Right) CellBounds(double x, double z, double reach, int n)
        {
            double size = MapSizeMetres / n, half = MapSizeMetres / 2;
            return (Math.Max(0, (int)Math.Floor((half - z - reach) / size)), Math.Min(n - 1, (int)Math.Floor((half - z + reach) / size)),
                Math.Max(0, (int)Math.Floor((x + half - reach) / size)), Math.Min(n - 1, (int)Math.Floor((x + half + reach) / size)));
        }

        private double CellDistanceSquared(double x, double z, int row, int column, double size)
        {
            double half = MapSizeMetres / 2, u = x + half, v = half - z;
            double dx = Math.Max(0, Math.Max(column * size - u, u - (column + 1) * size));
            double dz = Math.Max(0, Math.Max(row * size - v, v - (row + 1) * size));
            return dx * dx + dz * dz;
        }

        internal int SeaResolution => _fineSea?.Resolution ?? 0;

        internal (int Row, int Column) SeaPixelAt(double x, double z)
        {
            var bounds = CellBounds(x, z, 0, SeaResolution);
            return (bounds.Bottom, bounds.Right);
        }

        internal IEnumerable<(int Row, int Column)> SeaPixelsNear(double x, double z, double reach)
        {
            if (_fineSea == null) yield break;
            var bounds = CellBounds(x, z, reach, _fineSea.Resolution);
            double size = MapSizeMetres / _fineSea.Resolution;
            for (int r = bounds.Top; r <= bounds.Bottom; r++)
                for (int c = bounds.Left; c <= bounds.Right; c++)
                    if (_fineSea[r, c] && CellDistanceSquared(x, z, r, c, size) <= reach * reach) yield return (r, c);
        }

        internal double SeaPenetration(double x, double z, double reach)
        {
            if (!IsSeaAt(x, z)) return 0d;
            if (_fineSea == null) return double.PositiveInfinity;
            int n = _fineSea.Resolution;
            double size = MapSizeMetres / n, best = double.PositiveInfinity;
            var bounds = CellBounds(x, z, reach, n);
            for (int r = bounds.Top; r <= bounds.Bottom; r++)
                for (int c = bounds.Left; c <= bounds.Right; c++)
                    if (!_fineSea[r, c]) best = Math.Min(best, CellDistanceSquared(x, z, r, c, size));
            return Math.Sqrt(best);
        }

        internal int InlandSeedAt(double x, double z)
        {
            int cell = CellAt(x, z);
            return cell >= 0 && _seedSurfaces != null && !float.IsNaN(_seedSurfaces[cell]) ? cell : -1;
        }

        internal RoadPoint CellCentre(int row, int column, int resolution)
        {
            double size = MapSizeMetres / resolution, half = MapSizeMetres / 2d;
            return new RoadPoint((column + 0.5) * size - half, half - (row + 0.5) * size);
        }

        internal void Reclaim(HashSet<(int Row, int Column)> seaPixels, HashSet<int> inlandCells)
        {
            if (_fineSea != null && seaPixels.Count > 0)
            {
                int n = _fineSea.Resolution;
                var coarse = new HashSet<(int Row, int Column)>();
                foreach (var p in seaPixels)
                {
                    _fineSea.Clear(p.Row, p.Column);
                    coarse.Add(((int)((long)p.Row * Resolution / n), (int)((long)p.Column * Resolution / n)));
                }
                foreach (var cell in coarse)
                {
                    RoadPoint p = CellCentre(cell.Row, cell.Column, Resolution);
                    if (seaPixels.Contains(SeaPixelAt(p.X, p.Z))) _sea[cell.Row * Resolution + cell.Column] = false;
                }
            }
            foreach (int cell in inlandCells)
            {
                if (_seedDepths != null) _seedDepths[cell] = 0f;
                if (_seedSurfaces != null) _seedSurfaces[cell] = float.NaN;
            }
        }

        internal double DistanceToSea(double x, double z, double reach)
        {
            if (_fineSea == null) return Search(Resolution, reach, fine: false);
            // Fine sea can spill into the coarse cell next to a sea cell.
            if (double.IsPositiveInfinity(Search(Resolution, reach + CellSizeMetres * Math.Sqrt(2), fine: false)))
                return double.PositiveInfinity;
            return Search(_fineSea.Resolution, reach, fine: true);

            double Search(int n, double radius, bool fine)
            {
                double size = MapSizeMetres / n;
                var bounds = CellBounds(x, z, radius, n);
                double best = double.PositiveInfinity, limit = radius * radius;
                for (int r = bounds.Top; r <= bounds.Bottom; r++)
                    for (int c = bounds.Left; c <= bounds.Right; c++)
                    {
                        if (fine ? !_fineSea![r, c] : !_sea[r * n + c]) continue;
                        double distance = CellDistanceSquared(x, z, r, c, size);
                        if (!fine && _fineSea != null && distance <= limit) return Math.Sqrt(distance);
                        if (distance <= limit && distance < best) best = distance;
                    }
                return Math.Sqrt(best);
            }
        }

        public bool HasSea { get; }

        public IReadOnlyList<WaterBody> Bodies { get; private set; }

        /// <summary>True when the cell is sea; row 0 is the north edge, column 0 the west edge.</summary>
        public bool IsSea(int row, int column)
        {
            if (row < 0 || row >= Resolution || column < 0 || column >= Resolution) throw new ArgumentOutOfRangeException(nameof(row));
            return _sea[row * Resolution + column];
        }

        /// <summary>
        /// True when the point, in CS2 metres from the map centre (x east, z north), is sea. Points
        /// on the east and south edges belong to the last cells. Where the plan holds the finer
        /// coast the terrain was carved for, the point is judged on it, so the answer follows the
        /// mapped shore inside a cell.
        /// </summary>
        public bool IsSeaAt(double x, double z)
        {
            double half = MapSizeMetres / 2d;
            if (x < -half || x > half || z < -half || z > half) return false;
            if (_fineSea != null) return _fineSea.At(x, z, MapSizeMetres);
            int column = Math.Min(Resolution - 1, (int)Math.Floor((x + half) / CellSizeMetres));
            int row = Math.Min(Resolution - 1, (int)Math.Floor((half - z) / CellSizeMetres));
            return _sea[row * Resolution + column];
        }
    }

    public enum WaterBodyKind
    {
        Sea,
        Lake,
        River,
        Canal
    }

    /// <summary>One body of water: its kind, its surface height and the sources that hold it there.</summary>
    public sealed class WaterBody
    {
        public WaterBody(WaterBodyKind kind, string feature, double surfaceMetres, IEnumerable<WaterSource> sources, IEnumerable<CoursePoint>? course = null,
            IEnumerable<WaterCheckPoint>? checkPoints = null, IEnumerable<WaterCheckPoint>? outsidePoints = null, int plannedCells = 0)
        {
            Kind = kind;
            Feature = feature ?? string.Empty;
            SurfaceMetres = surfaceMetres;
            Sources = (sources ?? throw new ArgumentNullException(nameof(sources))).ToArray();
            Course = (course ?? new CoursePoint[0]).ToArray();
            CheckPoints = (checkPoints ?? new WaterCheckPoint[0]).ToArray();
            OutsidePoints = (outsidePoints ?? new WaterCheckPoint[0]).ToArray();
            PlannedCells = Math.Max(plannedCells, CheckPoints.Count);
        }

        /// <summary>
        /// Points spread evenly over the body's planned water cells (at most
        /// <see cref="WaterCoverage.MaximumPointsPerBody"/>), where the end-of-Import check reads the
        /// game's water depth; empty for the sea.
        /// </summary>
        public IReadOnlyList<WaterCheckPoint> CheckPoints { get; }

        /// <summary>
        /// For a lake or a creek, points on dry ground about 35 m outside its water, beyond the raised
        /// bank: water there means it spills or floods. Empty for rivers, canals and the sea.
        /// </summary>
        public IReadOnlyList<WaterCheckPoint> OutsidePoints { get; }

        /// <summary>How many water cells were planned for the body; the check points are a sample of them.</summary>
        public int PlannedCells { get; }

        /// <summary>
        /// For rivers and canals, the levelled water surface along the channel in flow order, from
        /// upstream to downstream; empty for lakes and the sea.
        /// </summary>
        public IReadOnlyList<CoursePoint> Course { get; }

        public WaterBodyKind Kind { get; }

        /// <summary>The source feature's name for the Import report.</summary>
        public string Feature { get; }

        /// <summary>Water surface relative to sea level, in fitted (game) metres; 0 for the sea.</summary>
        public double SurfaceMetres { get; }

        /// <summary>Empty for the sea: the game's sea level holds it.</summary>
        public IReadOnlyList<WaterSource> Sources { get; }

        // Water cells owned by this body, for the final grading and outlet checks.
        internal IReadOnlyList<int> SeedCells { get; set; } = Array.Empty<int>();
    }

    /// <summary>A point on a river or canal channel and the planned water surface there.</summary>
    public readonly struct CoursePoint
    {
        public CoursePoint(double x, double z, double surfaceMetres) { X = x; Z = z; SurfaceMetres = surfaceMetres; }

        /// <summary>CS2 metres from the map centre, east.</summary>
        public double X { get; }

        /// <summary>CS2 metres from the map centre, north.</summary>
        public double Z { get; }

        /// <summary>Water surface relative to sea level, in fitted (game) metres.</summary>
        public double SurfaceMetres { get; }
    }

    /// <summary>A planned water cell's centre and the water depth planned there.</summary>
    public readonly struct WaterCheckPoint
    {
        public WaterCheckPoint(double x, double z, double plannedDepthMetres) { X = x; Z = z; PlannedDepthMetres = plannedDepthMetres; }

        /// <summary>CS2 metres from the map centre, east.</summary>
        public double X { get; }

        /// <summary>CS2 metres from the map centre, north.</summary>
        public double Z { get; }

        /// <summary>Planned water depth in fitted (game) metres.</summary>
        public double PlannedDepthMetres { get; }
    }

    /// <summary>A water source: a circle that keeps the water at a height above its bed.</summary>
    public sealed class WaterSource
    {
        public WaterSource(double x, double z, double radiusMetres, double bedMetres, double surfaceMetres)
        {
            X = x; Z = z; RadiusMetres = radiusMetres; BedMetres = bedMetres; SurfaceMetres = surfaceMetres;
        }

        /// <summary>CS2 metres from the map centre, east.</summary>
        public double X { get; }

        /// <summary>CS2 metres from the map centre, north.</summary>
        public double Z { get; }

        public double RadiusMetres { get; }

        /// <summary>Bed height (the carved ground at the source) relative to sea level, in fitted (game) metres.</summary>
        public double BedMetres { get; }

        /// <summary>Water surface relative to sea level, in fitted (game) metres.</summary>
        public double SurfaceMetres { get; }
    }
}
