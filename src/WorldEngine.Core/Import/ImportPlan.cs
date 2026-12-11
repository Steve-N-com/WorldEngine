using System;
using System.Collections.Generic;

namespace WorldEngine.Core.Import
{
    /// <summary>
    /// Everything the Mod applies to the map, as plain data. A Layer that was not selected or
    /// could not be planned is null; the Import report says why.
    /// </summary>
    public sealed class ImportPlan
    {
        /// <summary>
        /// The selectable Layers in the order the Mod applies them. Trees come after every network Layer, so they are
        /// placed around the roads (and later paths and rail) rather than under them.
        /// </summary>
        /// <remarks>Paths come after rail so a path can share a node with a ground-level track, and
        /// before road names so the road pieces a path splits are named. Traffic control comes after
        /// paths (ticket #92): a path joining a road between its ends splits the road, and the game
        /// copies the road's upgrade flags (turn bans, crosswalk changes meant for its far ends) onto
        /// both halves, so the new node got them; set afterwards, they stay on the road ends meant.</remarks>
        public static readonly IReadOnlyList<Layer> ApplyOrder = Array.AsReadOnly(new[] { Layer.Terrain, Layer.Water, Layer.Ground, Layer.Roads, Layer.Roundabouts, Layer.CulDeSacs, Layer.Rail, Layer.Paths, Layer.TrafficControl, Layer.OutsideConnections, Layer.RoadUpgrades, Layer.RoadNames, Layer.Fences, Layer.Trees, Layer.NaturalResources, Layer.Climate });

        public ImportPlan(TerrainPlan? terrain, WaterPlan? water = null)
        {
            Terrain = terrain;
            Water = water;
        }

        public TerrainPlan? Terrain { get; }

        public WaterPlan? Water { get; }

        /// <summary>Regional climate targets for the Map Editor.</summary>
        public ClimatePlan? Climate { get; internal set; }

        /// <summary>The roads to hand to the game, in submission order.</summary>
        public RoadsPlan? Roads { get; internal set; }

        /// <summary>The walking and cycling paths to hand to the game after the roads, or null when the Paths Layer is not applied.</summary>
        public PathsPlan? Paths { get; internal set; }

        /// <summary>Street names to give the built roads, or null when the Road names Layer is not applied.</summary>
        public RoadNamesPlan? RoadNames { get; internal set; }

        /// <summary>The control to set on junctions once the roads are built, or null when the Traffic control Layer has nothing to apply.</summary>
        public TrafficControlPlan? TrafficControl { get; internal set; }

        /// <summary>The upgrades to set on the built roads (after every network pass, which may split their edges), or null when the Road upgrades Layer is not applied.</summary>
        public RoadUpgradesPlan? RoadUpgrades { get; internal set; }

        /// <summary>The turning circles to place on road ends once the roads are built, or null when the Cul-de-sacs Layer has nothing to apply.</summary>
        public CulDeSacsPlan? CulDeSacs { get; internal set; }

        /// <summary>The game's roundabouts to place on junctions once the roads are built, or null when the Roundabouts Layer has nothing to apply.</summary>
        public RoundaboutsPlan? Roundabouts { get; internal set; }

        /// <summary>The drawable fences and hedges to place after other networks.</summary>
        public RoadsPlan? Fences { get; internal set; }

        /// <summary>The trees to place, or null when the Trees Layer is not applied.</summary>
        public TreesPlan? Trees { get; internal set; }

        /// <summary>The Rail Layer's tracks, null when the Layer was not planned.</summary>
        public RailPlan? Rail { get; internal set; }

        /// <summary>Mapped passenger stops, ready to match to the built networks.</summary>
        public TransitStopsPlan? TransitStops { get; internal set; }

        /// <summary>The ground paint, or null when the Ground Layer is not applied. Painted after the water, before roads and trees.</summary>
        public GroundPlan? Ground { get; internal set; }

        /// <summary>The natural resources, or null when the Natural resources Layer is not applied. Written after the trees.</summary>
        public NaturalResourcesPlan? NaturalResources { get; internal set; }

        /// <summary>The roads and tracks planned to end on the map border, or null when the Outside connections Layer is not applied.</summary>
        public OutsideConnectionsPlan? OutsideConnections { get; internal set; }

        /// <summary>Places the panel can send the camera to: the map centre and the planned lakes and rivers (<see cref="GoToTargets"/>).</summary>
        public IReadOnlyList<GoToTarget> GoToTargets { get; internal set; } = Array.Empty<GoToTarget>();
    }

    /// <summary>
    /// The playable-area heightmap, ready for the game: R16 samples in the game's row order (first
    /// row is the south edge), plus the height scale and offset to apply with them. The offset is
    /// relative to sea level; the Mod adds the map's current sea level.
    /// </summary>
    public sealed class TerrainPlan
    {
        private readonly byte[] _heightsR16;

        public TerrainPlan(int resolution, double gridSpacingMetres, byte[] heightsR16, double heightScaleMetres, double heightOffsetMetres, string source,
            SurroundingsPlan? surroundings = null)
        {
            if (resolution < 2) throw new ArgumentOutOfRangeException(nameof(resolution));
            if (heightsR16 == null || heightsR16.Length != checked(resolution * resolution * 2))
                throw new ArgumentException("The heightmap must hold resolution x resolution R16 samples.", nameof(heightsR16));
            Resolution = resolution;
            GridSpacingMetres = gridSpacingMetres;
            _heightsR16 = heightsR16;
            HeightScaleMetres = heightScaleMetres;
            HeightOffsetMetres = heightOffsetMetres;
            Source = source ?? string.Empty;
            Surroundings = surroundings;
        }

        /// <summary>The terrain around the playable area, or null when it could not be planned.</summary>
        public SurroundingsPlan? Surroundings { get; }

        /// <summary>Samples per side of the square heightmap.</summary>
        public int Resolution { get; }

        /// <summary>Distance between neighbouring samples in CS2 metres.</summary>
        public double GridSpacingMetres { get; }

        /// <summary>Little-endian 16-bit samples, row by row from the south edge.</summary>
        public byte[] HeightsR16 => _heightsR16;

        /// <summary>Height in metres that the full 16-bit range spans.</summary>
        public double HeightScaleMetres { get; }

        /// <summary>Height relative to sea level of raw sample 0.</summary>
        public double HeightOffsetMetres { get; }

        /// <summary>The elevation source used, in words for the Import report.</summary>
        public string Source { get; }

        /// <summary>Height above sea level of a sample; row 0 is the north edge, column 0 the west edge.</summary>
        public float HeightMetres(int row, int column)
        {
            if (row < 0 || row >= Resolution || column < 0 || column >= Resolution) throw new ArgumentOutOfRangeException(nameof(row));
            int index = ((Resolution - 1 - row) * Resolution + column) * 2;
            int raw = _heightsR16[index] | (_heightsR16[index + 1] << 8);
            return (float)(HeightOffsetMetres + raw * HeightScaleMetres / ushort.MaxValue);
        }

        /// <summary>
        /// Height above sea level at a point in CS2 metres from the map centre (x east, z north),
        /// interpolated between the four samples around it; points off the grid take its edge.
        /// Samples sit on a square grid centred on the map, <see cref="GridSpacingMetres"/> apart.
        /// </summary>
        public double HeightAt(double x, double z) => Interpolate(_heightsR16, x, z);

        internal double HeightWithPatch(RoadPoint at, Dictionary<(int Row, int Column), double> patch)
        {
            (int r, int c, double y, double x) = InterpolationCell(at);
            double At(int row, int column) => patch.TryGetValue((row, column), out double h) ? h : HeightMetres(row, column);
            double top = At(r, c) + (At(r, c + 1) - At(r, c)) * x;
            double bottom = At(r + 1, c) + (At(r + 1, c + 1) - At(r + 1, c)) * x;
            return top + (bottom - top) * y;
        }

        internal (int Row, int Column, double AlongRow, double AlongColumn) InterpolationCell(RoadPoint at)
        {
            double step = GridSpacingMetres, half = step * (Resolution - 1) / 2;
            double row = Math.Max(0, Math.Min(Resolution - 1, (half - at.Z) / step));
            double col = Math.Max(0, Math.Min(Resolution - 1, (half + at.X) / step));
            int r = Math.Min((int)row, Resolution - 2), c = Math.Min((int)col, Resolution - 2);
            return (r, c, row - r, col - c);
        }

        private double Interpolate(byte[] r16, double x, double z)
        {
            double half = GridSpacingMetres * (Resolution - 1) / 2d;
            double fc = Math.Max(0d, Math.Min(Resolution - 1, (x + half) / GridSpacingMetres));
            double fr = Math.Max(0d, Math.Min(Resolution - 1, (half - z) / GridSpacingMetres));
            int c = Math.Min((int)fc, Resolution - 2), r = Math.Min((int)fr, Resolution - 2);
            double ax = fc - c, ay = fr - r;
            double h00 = Decode(r16, r, c), h01 = Decode(r16, r, c + 1), h10 = Decode(r16, r + 1, c), h11 = Decode(r16, r + 1, c + 1);
            double top = h00 + (h01 - h00) * ax;
            double bottom = h10 + (h11 - h10) * ax;
            return top + (bottom - top) * ay;
        }

        private float Decode(byte[] r16, int row, int column)
        {
            int index = ((Resolution - 1 - row) * Resolution + column) * 2;
            int raw = r16[index] | (r16[index + 1] << 8);
            return (float)(HeightOffsetMetres + raw * HeightScaleMetres / ushort.MaxValue);
        }

        // The heights before smoothing, fitted like the planned ones; null when nothing was smoothed
        // or once the roads have used them (Cuttings).
        private byte[]? _unsmoothedR16;

        /// <summary>Keeps the heights before smoothing (same grid and fit) for <see cref="Cuttings"/>.</summary>
        internal void KeepUnsmoothed(byte[] heightsR16)
        {
            if (heightsR16 == null || heightsR16.Length != _heightsR16.Length) throw new ArgumentException("The unsmoothed heights must use the same grid.", nameof(heightsR16));
            _unsmoothedR16 = heightsR16;
        }

        /// <summary>True while the heights before smoothing are kept.</summary>
        internal bool HasUnsmoothed => _unsmoothedR16 != null;

        /// <summary>The height before smoothing at a point (as <see cref="HeightAt"/>); the planned height when none is kept.</summary>
        internal double UnsmoothedHeightAt(double x, double z) => Interpolate(_unsmoothedR16 ?? _heightsR16, x, z);

        /// <summary>Lets the heights before smoothing go (the game never needs them).</summary>
        internal void ForgetUnsmoothed() => _unsmoothedR16 = null;

        internal TerrainPlan CopyHeights()
        {
            var copy = new TerrainPlan(Resolution, GridSpacingMetres, (byte[])_heightsR16.Clone(), HeightScaleMetres, HeightOffsetMetres, Source, Surroundings);
            copy._unsmoothedR16 = _unsmoothedR16;
            return copy;
        }

        internal void RestoreHeights(TerrainPlan copy)
        {
            Array.Copy(copy._heightsR16, _heightsR16, _heightsR16.Length);
            _unsmoothedR16 = copy._unsmoothedR16;
        }

        /// <summary>The sample position (row from the north edge, column from the west) of a point, and the sample's own position.</summary>
        internal (int Row, int Column) SampleOf(double x, double z)
        {
            double half = GridSpacingMetres * (Resolution - 1) / 2d;
            return ((int)Math.Round((half - z) / GridSpacingMetres), (int)Math.Round((x + half) / GridSpacingMetres));
        }

        /// <summary>Where a sample lies, in CS2 metres from the map centre.</summary>
        internal (double X, double Z) PositionOf(int row, int column)
        {
            double half = GridSpacingMetres * (Resolution - 1) / 2d;
            return (column * GridSpacingMetres - half, half - row * GridSpacingMetres);
        }

        /// <summary>Lowers a sample to a height above sea level (never raises it).</summary>
        internal void LowerTo(int row, int column, double metres)
        {
            if (row < 0 || row >= Resolution || column < 0 || column >= Resolution) return;
            int index = ((Resolution - 1 - row) * Resolution + column) * 2;
            int raw = _heightsR16[index] | (_heightsR16[index + 1] << 8);
            double q = (metres - HeightOffsetMetres) * ushort.MaxValue / HeightScaleMetres;
            ushort value = (ushort)Math.Max(0d, Math.Min(ushort.MaxValue, Math.Round(q, MidpointRounding.AwayFromZero)));
            if (value >= raw) return;
            _heightsR16[index] = (byte)value;
            _heightsR16[index + 1] = (byte)(value >> 8);
        }

        /// <summary>Raises a sample to a height above sea level (never lowers it).</summary>
        internal void RaiseTo(int row, int column, double metres)
        {
            if (row < 0 || row >= Resolution || column < 0 || column >= Resolution) return;
            int index = ((Resolution - 1 - row) * Resolution + column) * 2;
            int raw = _heightsR16[index] | (_heightsR16[index + 1] << 8);
            double q = (metres - HeightOffsetMetres) * ushort.MaxValue / HeightScaleMetres;
            ushort value = (ushort)Math.Max(0d, Math.Min(ushort.MaxValue, Math.Ceiling(q)));
            if (value <= raw) return;
            _heightsR16[index] = (byte)value;
            _heightsR16[index + 1] = (byte)(value >> 8);
        }
    }

    /// <summary>
    /// The game's world heightmap: the terrain around the playable area, centred on it. R16 samples
    /// in the game's row order with the same height scale and offset as the playable heightmap, so
    /// the two meet without a step.
    /// </summary>
    public sealed class SurroundingsPlan
    {
        /// <summary>The surroundings' feature name in the terrain Layer's Import report.</summary>
        public const string ReportFeature = "Surroundings elevation";

        /// <summary>The optional sea-floor feature in the terrain Layer's Import report.</summary>
        public const string SeaFloorReportFeature = "Surroundings sea floor";

        private readonly byte[] _heightsR16;

        public SurroundingsPlan(int resolution, double sizeMetres, byte[] heightsR16, double heightScaleMetres, double heightOffsetMetres, string source)
        {
            if (resolution < 2) throw new ArgumentOutOfRangeException(nameof(resolution));
            if (heightsR16 == null || heightsR16.Length != checked(resolution * resolution * 2))
                throw new ArgumentException("The heightmap must hold resolution x resolution R16 samples.", nameof(heightsR16));
            Resolution = resolution;
            SizeMetres = sizeMetres;
            _heightsR16 = heightsR16;
            HeightScaleMetres = heightScaleMetres;
            HeightOffsetMetres = heightOffsetMetres;
            Source = source ?? string.Empty;
        }

        /// <summary>Samples per side; the game requires the playable heightmap's resolution.</summary>
        public int Resolution { get; }

        /// <summary>Width of the whole world square in CS2 metres, playable area included.</summary>
        public double SizeMetres { get; }

        /// <summary>Little-endian 16-bit samples, row by row from the south edge.</summary>
        public byte[] HeightsR16 => _heightsR16;

        /// <summary>Equal to the playable terrain's height scale.</summary>
        public double HeightScaleMetres { get; }

        /// <summary>Equal to the playable terrain's height offset.</summary>
        public double HeightOffsetMetres { get; }

        /// <summary>The elevation source used, in words for the Import report.</summary>
        public string Source { get; }

        /// <summary>Height above sea level of a sample; row 0 is the north edge, column 0 the west edge.</summary>
        public float HeightMetres(int row, int column)
        {
            if (row < 0 || row >= Resolution || column < 0 || column >= Resolution) throw new ArgumentOutOfRangeException(nameof(row));
            int index = ((Resolution - 1 - row) * Resolution + column) * 2;
            int raw = _heightsR16[index] | (_heightsR16[index + 1] << 8);
            return (float)(HeightOffsetMetres + raw * HeightScaleMetres / ushort.MaxValue);
        }
    }
}
