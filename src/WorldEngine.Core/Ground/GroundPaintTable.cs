using System;
using System.Collections.Generic;

namespace WorldEngine.Core.Ground
{
    /// <summary>What the ground of one cell looks like, decided from land cover and OpenStreetMap.</summary>
    public enum GroundClass : byte
    {
        /// <summary>Left to the game: its own grass, dirt and rock by slope (lawns, towns, snow, water).</summary>
        None,

        /// <summary>A ploughed field: bare earth.</summary>
        FarmlandPloughed,

        /// <summary>A harvested or ripe field: straw-coloured.</summary>
        FarmlandStubble,

        /// <summary>A field with a green crop: the game's own grass.</summary>
        FarmlandGreen,

        /// <summary>Shrubland, heath, and grassland in a dry climate.</summary>
        DryGrass,

        /// <summary>Bare rock, scree and sparse ground, as above the tree line: left to the game's own rock.</summary>
        Bare,

        /// <summary>Beaches, dunes and sand.</summary>
        Sand,

        /// <summary>The ground under tree cover.</summary>
        ForestFloor,

        /// <summary>Marsh, bog and other wetland.</summary>
        Wetland,

        /// <summary>Cropland with no field boundaries in the data (or a field too small or too large to be one): one calm look.</summary>
        Cropland,

        /// <summary>Built-up land in a place on the arid set, painted only under trial (<see cref="GroundPaintTable.AridTown"/>).</summary>
        Town,

        /// <summary>Mapped lawns and maintained grass, green even on the desert set.</summary>
        Lawn
    }

    /// <summary>One class's paint: the game's paint slot (1 to 4) and how strongly it is painted (1 to 255).</summary>
    public sealed class GroundPaint
    {
        public GroundPaint(int slot, byte weight)
        {
            if (slot < 1 || slot > 4) throw new ArgumentOutOfRangeException(nameof(slot));
            if (weight == 0) throw new ArgumentOutOfRangeException(nameof(weight));
            Slot = slot;
            Weight = weight;
        }

        /// <summary>The game's paint slot: Extra1 to Extra4 of the map's terrain render settings.</summary>
        public int Slot { get; }

        /// <summary>Paint strength, 255 = full; the game keeps 16 steps (4 bits per slot).</summary>
        public byte Weight { get; }
    }

    /// <summary>
    /// THE table to tune after a run in the game: which ground class goes in which paint slot, how
    /// strongly, which source class becomes which ground class, and the shape settings of the paint.
    /// The game has exactly four paint slots (TerrainMaterialType Extra1..Extra4, CS2 1.6.4f1); a map
    /// chooses their textures in the editor's terrain render settings. On the default settings they
    /// are 1 dry grass, 2 forest floor, 3 light dirt, 4 sand (the Mod logs the texture names it finds).
    /// The game's own grass, dirt and rock (by height and slope, from the heightmap) show wherever no
    /// slot is painted, so rock is never painted: bare rock and steep slopes are left to the game.
    /// </summary>
    public static class GroundPaintTable
    {
        public const int DryGrassSlot = 1, ForestFloorSlot = 2, DirtSlot = 3, SandSlot = 4;

        private static readonly Dictionary<GroundClass, GroundPaint> Paints = new Dictionary<GroundClass, GroundPaint>
        {
            { GroundClass.FarmlandPloughed, new GroundPaint(DirtSlot, 215) },
            { GroundClass.FarmlandStubble, new GroundPaint(DryGrassSlot, 235) },
            { GroundClass.Cropland, new GroundPaint(DryGrassSlot, 115) },
            { GroundClass.DryGrass, new GroundPaint(DryGrassSlot, 190) },
            { GroundClass.Sand, new GroundPaint(SandSlot, 255) },
            { GroundClass.ForestFloor, new GroundPaint(ForestFloorSlot, 215) },
            { GroundClass.Wetland, new GroundPaint(ForestFloorSlot, 255) }
        };

        /// <summary>
        /// Under trial (experiments.txt "aridtown=slot:weight", 2026-12-03; null = off until the owner has seen it): the
        /// paint of built-up land on the arid set, whose own ground showed strong orange over the whole of Phoenix.
        /// </summary>
        public static GroundPaint? AridTown;
        private static readonly GroundPaint GreenGrass = new GroundPaint(DryGrassSlot, 190);

        /// <summary>The paint of a class, or null for a class left to the game (green fields, bare rock, towns, lawns).</summary>
        public static GroundPaint? For(GroundClass kind) => Paints.TryGetValue(kind, out GroundPaint? paint) ? paint : null;

        /// <summary>
        /// The paint of a class on a set of terrain textures (<see cref="TerrainSet"/>). The slots do not show the same
        /// thing in every set: the arid set's own ground is dry grass and its slot 1 a greener grass, so dry grassland
        /// and stubble are left to the ground there. The alpine set's slot 3 is gravel, not soil, so
        /// ploughed fields are left to the ground. Elsewhere as on the temperate set.
        /// </summary>
        public static GroundPaint? For(GroundClass kind, TerrainSet set)
        {
            if (kind == GroundClass.Town) return set == TerrainSet.Arid ? AridTown : null;
            if (set == TerrainSet.Arid)
            {
                if (kind == GroundClass.DryGrass || kind == GroundClass.FarmlandStubble) return null;
                if (kind == GroundClass.Lawn || kind == GroundClass.FarmlandGreen) return GreenGrass;
                // Unbounded cropland keeps the table's lighter slot 1 wash.
            }
            if (set == TerrainSet.Alpine && kind == GroundClass.FarmlandPloughed) return null;
            return For(kind);
        }

        /// <summary>True for cropland of any look.</summary>
        public static bool IsFarmland(GroundClass kind) =>
            kind == GroundClass.FarmlandPloughed || kind == GroundClass.FarmlandStubble || kind == GroundClass.FarmlandGreen || kind == GroundClass.Cropland;

        /// <summary>What each slot shows on the game's default terrain render settings, for the report.</summary>
        public static string DefaultLook(int slot) =>
            slot == DryGrassSlot ? "dry grass" : slot == ForestFloorSlot ? "forest floor" : slot == DirtSlot ? "light dirt" : slot == SandSlot ? "sand" : "?";

        /// <summary>
        /// Share of fields of each kind where summers are dry (arid or Mediterranean, as Davis):
        /// ploughed, stubble, green (sums to 1). Picked per field by a stable hash.
        /// </summary>
        public static readonly double[] FieldShares = { 0.40, 0.35, 0.25 };

        /// <summary>
        /// The same where summers are wet (as Wisconsin): in summer imagery most fields carry a green
        /// crop, so most are left to the game's grass and few show bare earth.
        /// </summary>
        public static readonly double[] FieldSharesWetSummer = { 0.12, 0.23, 0.65 };

        /// <summary>The field shares for a climate: <see cref="FieldShares"/> where summers are dry, else <see cref="FieldSharesWetSummer"/>.</summary>
        public static double[] FieldSharesFor(bool drySummer) => drySummer ? FieldShares : FieldSharesWetSummer;

        /// <summary>Each painted field gets its own strength between this and 1 (stable hash), so neighbouring fields differ.</summary>
        public const double WeakestField = 0.8;

        /// <summary>A field smaller than this (real hectares) gets the calm cropland look.</summary>
        public const double SmallestFieldHectares = 0.5;

        /// <summary>
        /// A piece of cropland larger than this (real hectares) had no boundary data to cut it, so it
        /// gets the calm look instead of one look over many real fields. A US section is 259 ha.
        /// </summary>
        public const double LargestFieldHectares = 300;

        /// <summary>Ploughed and stubble fields show faint strips along their long edge, this far apart (real metres)...</summary>
        public const double FieldStripMetres = 24;

        /// <summary>...and this much weaker in the strips' troughs (0 = no strips).</summary>
        public const double FieldStripDepth = 0.25;

        /// <summary>Slopes from this steepness (degrees, in the game's terrain) fade their paint out...</summary>
        public const double SteepFadeStartDegrees = 30;

        /// <summary>...and from this steepness hold none, so the game's own rock shows.</summary>
        public const double SteepBareDegrees = 40;

        /// <summary>
        /// Under trial (experiments.txt "steep=fade:bare", 2026-12-04; the two constants above until the owner has seen
        /// it): the same two angles as used by an Import. Kauai's forested cliffs came out as bare tan rock.
        /// </summary>
        public static double SteepFadeStart = SteepFadeStartDegrees, SteepBare = SteepBareDegrees;

        /// <summary>Half-width of the soft edge between two looks, in cells of the class grid (about 17 m on a 14 km map).</summary>
        public const double SoftEdgeCells = 2.5;

        /// <summary>Half-width of the edge of sand: beaches and dunes end crisply, as they do.</summary>
        public const double SharpEdgeCells = 1.5;

        /// <summary>A tree cover cell is forest floor only where the tree cover within this many cells (tent-weighted)...</summary>
        public const double ForestDensityCells = 4;

        /// <summary>...is at least this share; else it is scattered trees (street trees, gardens) and left to the game's grass.</summary>
        public const double ForestDensityLow = 0.4;

        /// <summary>Land cover trees with at least <see cref="TownTreesBuiltShare"/> built-up land within this many cells (tent-weighted)...</summary>
        public const double TownTreesCells = 8;

        /// <summary>...are a town's street and garden trees, not a wood: no forest floor (a mapped wood keeps it).</summary>
        public const double TownTreesBuiltShare = 0.15;

        /// <summary>Outlines wobble by up to this many cells, so cell runs and polygon corners look natural...</summary>
        public const double EdgeWobbleCells = 1.0;

        /// <summary>...over this many cells...</summary>
        public const double EdgeWobbleWavelengthCells = 9;

        /// <summary>...plus a slow sway of up to this many cells (about 14 m), so long straight polygon sides bend gently...</summary>
        public const double EdgeSwayCells = 2;

        /// <summary>...over this many cells (about 280 m). The water's edge, bare rock and steep slopes do not move.</summary>
        public const double EdgeSwayWavelengthCells = 40;

        /// <summary>Large areas of one look vary gently in strength by up to this share...</summary>
        public const double ToneVariation = 0.3;

        /// <summary>...over two scales, in CS2 metres.</summary>
        public const double ToneBroadMetres = 320, ToneFineMetres = 70;

        /// <summary>How far, in cells, paint can reach beyond the cells of its class: blur, wobble and the forest density together.</summary>
        public const int PaintReachCells = 6;

        /// <summary>Land cover patches smaller than about this (cells across) are absorbed by their surroundings.</summary>
        public const int SpeckleRadiusCells = 2;

        /// <summary>
        /// ESA WorldCover 2021 class to ground class. Grassland is dry grass only where the climate
        /// is dry in summer (arid or Mediterranean); snow, built-up and water are left to the game.
        /// </summary>
        public static GroundClass FromWorldCover(byte code, bool dryClimate)
        {
            switch (code)
            {
                case 10: return GroundClass.ForestFloor;   // tree cover
                case 20: return GroundClass.DryGrass;      // shrubland
                case 30: return dryClimate ? GroundClass.DryGrass : GroundClass.None; // grassland
                case 40: return GroundClass.Cropland;      // cropland: cut into fields along real boundaries
                case 60: return GroundClass.Bare;          // bare or sparse vegetation
                case 90: return GroundClass.Wetland;       // herbaceous wetland
                case 95: return GroundClass.Wetland;       // mangroves
                case 100: return GroundClass.Bare;         // moss and lichen
                default: return GroundClass.None;          // 50 built-up, 70 snow and ice, 80 water, 0 no data
            }
        }

        /// <summary>
        /// OpenMapTiles <c>landcover</c> class and subclass (OpenStreetMap landuse/natural) to a
        /// ground class; null when the feature says nothing about the ground. OpenStreetMap wins
        /// over WorldCover where it has a feature, including lawns and parks (None).
        /// </summary>
        public static GroundClass? FromOpenStreetMap(string? landClass, string? subclass)
        {
            switch (landClass)
            {
                case "farmland": return subclass == "orchard" || subclass == "vineyard" ? (GroundClass?)null : GroundClass.Cropland;
                case "rock": return GroundClass.Bare;
                case "sand": return GroundClass.Sand;
                case "wetland": return GroundClass.Wetland;
                case "wood": return GroundClass.ForestFloor;
                case "grass":
                    if (subclass == "grass" || subclass == "lawn" || subclass == "park" || subclass == "golf_course" || subclass == "recreation_ground")
                        return GroundClass.Lawn;
                    return subclass == "heath" || subclass == "scrub" || subclass == "fell" ? GroundClass.DryGrass : GroundClass.None;
                default: return null;
            }
        }

        /// <summary>The preview paint of a mapped subclass. WorldCover's broad bare class also includes sparse plants.</summary>
        internal static byte MappedPaintSlot(string? landClass, string? subclass)
        {
            if (landClass == "rock" && (subclass == "bare_rock" || subclass == "scree")) return DirtSlot;
            if (landClass == "wetland" && (subclass == "tidalflat" || subclass == "mud")) return SandSlot;
            return 0;
        }

        /// <summary>Where OpenStreetMap features overlap, the higher rank wins.</summary>
        public static int Rank(GroundClass kind) =>
            kind == GroundClass.Sand ? 6 : kind == GroundClass.Bare ? 5 : kind == GroundClass.Wetland ? 4
            : IsFarmland(kind) ? 3 : kind == GroundClass.None || kind == GroundClass.Lawn ? 2 : 1;
    }
}
